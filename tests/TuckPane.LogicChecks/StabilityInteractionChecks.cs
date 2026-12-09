using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

internal static class StabilityInteractionChecks
{
    internal static async Task DropAsync()
    {
        CheckDropResult();
        foreach (string outcome in new[] { "success", "failure", "cancel" })
        {
            int incoming = 0, mode = 0, reset = 0, complete = 0;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task operation = IncomingDropOperation.RunAsync(() => complete++,
                () => { incoming++; return new Cleanup(() => incoming--); },
                () => { mode++; return new Cleanup(() => mode--); },
                _ => release.Task, () => reset++);
            Require(!operation.IsCompleted && incoming == 1 && mode == 1 && reset == 0 && complete == 0,
                "A delayed drop must hold both guards and defer completion.");
            Exception? error = null;
            if (outcome == "failure") release.SetException(new IOException("expected drop failure"));
            else if (outcome == "cancel") release.SetCanceled();
            else release.SetResult();
            try { await operation; }
            catch (Exception ex) { error = ex; }
            Require(incoming == 0 && mode == 0 && reset == 1 && complete == 1,
                "Every drop outcome must release both guards, reset and complete exactly once.");
            Require(outcome switch { "failure" => error is IOException, "cancel" => error is OperationCanceledException, _ => error is null },
                "Drop cleanup must preserve the action's success, failure or cancellation.");
        }
        int completedAfterResetFailure = 0;
        try
        {
            await IncomingDropOperation.RunAsync(() => completedAfterResetFailure++,
                () => new Cleanup(() => { }), () => new Cleanup(() => { }),
                _ => Task.CompletedTask, () => throw new IOException("expected reset failure"));
        }
        catch (IOException ex) when (ex.Message == "expected reset failure") { }
        Require(completedAfterResetFailure == 1, "A reset failure must still complete the deferral.");
        await CheckEarlyDropCompletionAsync();
        await CheckDropTransfersAsync();
        await CheckBulkCopyAllocationsAsync();
        await CheckLargeCopyRecoveryAsync();
        await CheckCopyMetadataAsync();
        CheckCatalogNamesAndHandles();
        await CheckDuplicateTransferSourcesAsync();
        Console.WriteLine("PASS --stability drop: effect mapping, deferral cleanup, partial move/copy feedback and executable shortcut preservation; isolated files, no GUI.");
    }

    private static async Task CheckBulkCopyAllocationsAsync()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT") ??
            throw new InvalidOperationException("The bulk copy check requires an isolated test directory.");
        string source = Directory.CreateDirectory(Path.Combine(root, "bulk-source")).FullName;
        var storage = new StorageService(Path.Combine(root, "bulk-destination"));
        string warmup = Path.Combine(source, "warmup.txt");
        File.WriteAllText(warmup, "warm storage path");
        await storage.CopyBatchAsync([warmup], null, CancellationToken.None);

        const int fileCount = 256;
        var inputs = new string[fileCount];
        for (int index = 0; index < inputs.Length; index++)
        {
            inputs[index] = Path.Combine(source, $"paper-{index:D3}.txt");
            File.WriteAllText(inputs[index], $"a small numbered document {index:D3}");
        }

        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        IReadOnlyList<TransferOutcome> outcomes = await storage.CopyBatchAsync(inputs, null, CancellationToken.None);
        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        Console.WriteLine($"Bulk copy, {fileCount} files: allocated {allocated / (1024d * 1024):F2} MiB; elapsed {elapsedMs:F1} ms.");
        Require(outcomes.Count == fileCount && outcomes.All(outcome => outcome.Status == TransferStatus.Copied &&
            outcome.DestinationPath is { } path && File.ReadAllText(path) == File.ReadAllText(outcome.SourcePath)),
            "The bulk copy must preserve each small file and its source.");
        Require(allocated < 32L * 1024 * 1024, "A few hundred tiny files must not allocate hundreds of megabytes for copy buffers.");
    }

    private static async Task CheckLargeCopyRecoveryAsync()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT")!;
        var storage = new StorageService(Path.Combine(root, "large-destination"));
        string source = Path.Combine(root, "large.bin");
        const int mebibyte = 1024 * 1024;
        var payload = new byte[3 * mebibyte + 127];
        new Random(17).NextBytes(payload);
        File.WriteAllBytes(source, payload);
        DateTime lastWrite = new(2020, 4, 23, 3, 14, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, lastWrite);

        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using var cancelled = new CancellationTokenSource();
            TransferOutcome stop = (await storage.CopyBatchAsync([source], new InlineTransferProgress(cancelled.Cancel), cancelled.Token)).Single();
            Require(stop.Status == TransferStatus.Cancelled && File.Exists(source) &&
                !Directory.EnumerateFileSystemEntries(storage.ItemsRoot).Any(),
                "Cancellation after the first data block must discard staging and keep the original.");
        }
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        Console.WriteLine($"Eight cancelled, multi-block copies: allocated {allocated / (double)mebibyte:F2} MiB.");
        Require(allocated < 6L * mebibyte, "Repeated cancellations must return and reuse the large copy buffer.");

        int blocks = 0;
        TransferOutcome retry = (await storage.CopyBatchAsync([source], new InlineTransferProgress(() => blocks++), CancellationToken.None)).Single();
        Require(retry.Status == TransferStatus.Copied && retry.DestinationPath is { } destination && blocks >= 4 &&
            File.ReadAllBytes(destination).AsSpan().SequenceEqual(payload) && File.GetLastWriteTimeUtc(destination) == lastWrite,
            "Retry must copy the complete multi-block file and preserve its timestamp after cancellation.");

        string empty = Path.Combine(root, "empty.txt");
        File.WriteAllText(empty, "");
        TransferOutcome emptyResult = (await storage.CopyBatchAsync([empty], null, CancellationToken.None)).Single();
        Require(emptyResult.Status == TransferStatus.Copied && emptyResult.DestinationPath is { } emptyDestination &&
            new FileInfo(emptyDestination).Length == 0, "An empty file must still produce a valid empty copy.");
        Console.WriteLine("PASS large batch recovery: every cancelled staging file cleared, full multi-block bytes and timestamp verified on retry, empty file preserved.");
    }

    private static async Task CheckCopyMetadataAsync()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT")!;
        if (Path.GetPathRoot(root) is not { Length: 3 } volume || new DriveInfo(volume).DriveFormat != "NTFS")
        {
            Console.WriteLine("SKIP copy metadata: requires an NTFS fixture.");
            return;
        }

        string sourceFolder = Directory.CreateDirectory(Path.Combine(root, "metadata-source")).FullName;
        var storage = new StorageService(Path.Combine(root, "metadata-destination"));
        const string sourceBody = "An isolated downloaded document";
        const string internetZone = "[ZoneTransfer]\r\nZoneId=3\r\n";
        const string extraData = "File metadata used by another application";
        try
        {
            foreach (string name in new[] { "alpha.txt", "bravo.txt" })
            {
                string source = Path.Combine(sourceFolder, name);
                File.WriteAllText(source, sourceBody);
                File.WriteAllText(source + ":Zone.Identifier", internetZone);
                File.WriteAllText(source + ":FixtureAnnotation", extraData);
                File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);
            }

            using var cancellation = new CancellationTokenSource();
            var progress = new InlineTransferProgress(value =>
            {
                if (value.BytesCopied > sourceBody.Length) cancellation.Cancel();
            });
            TransferOutcome cancelled = (await storage.CopyBatchAsync([sourceFolder], progress, cancellation.Token)).Single();
            Require(cancelled.Status == TransferStatus.Cancelled &&
                !Directory.EnumerateFileSystemEntries(storage.ItemsRoot).Any() && Directory.GetFiles(sourceFolder).Length == 2,
                "Cancelling a folder copy after copying a read-only file must remove staging and keep both originals.");

            TransferOutcome retried = (await storage.CopyBatchAsync([sourceFolder], null, CancellationToken.None)).Single();
            Require(retried.Status == TransferStatus.Copied && retried.DestinationPath is { } destination &&
                Directory.GetFiles(destination).Length == 2 && Directory.GetFiles(destination).All(file =>
                    File.ReadAllText(file) == sourceBody && File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) &&
                    File.ReadAllText(file + ":Zone.Identifier") == internetZone && File.ReadAllText(file + ":FixtureAnnotation") == extraData),
                "Copying a folder must retain file contents, read-only flags, and both named streams.");
            Console.WriteLine("PASS Windows copy metadata: read-only and named streams kept through cancellation and retry.");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(sourceFolder)
                         .Concat(Directory.EnumerateFiles(storage.ItemsRoot, "*", SearchOption.AllDirectories)))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    private static void CheckCatalogNamesAndHandles()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT")!;
        var storage = new StorageService(Path.Combine(root, "bulk-destination"));
        Directory.CreateDirectory(Path.Combine(storage.ItemsRoot, ".config"));
        Directory.CreateDirectory(Path.Combine(storage.ItemsRoot, "Project.v2"));
        File.WriteAllText(Path.Combine(storage.ItemsRoot, "Launcher.lnk"), "inert shortcut fixture");
        _ = storage.ReadItems(); // Warm ordinary I/O, then release baseline registry handles.
        GC.Collect();
        GC.WaitForPendingFinalizers();

        using Process process = Process.GetCurrentProcess();
        bool noGc = GC.TryStartNoGCRegion(32 * 1024 * 1024);
        IReadOnlyList<WidgetItem> items;
        int additionalHandles;
        double elapsedMs;
        try
        {
            process.Refresh();
            int before = process.HandleCount;
            long started = Stopwatch.GetTimestamp();
            items = storage.ReadItems();
            elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            process.Refresh();
            additionalHandles = process.HandleCount - before;
        }
        finally
        {
            if (noGc) GC.EndNoGCRegion();
        }

        string dotFolder = items.Single(item => item.RelativeName == ".config").Name;
        string projectFolder = items.Single(item => item.RelativeName == "Project.v2").Name;
        string txt = items.Single(item => item.RelativeName == "paper-000.txt").Name;
        string shortcut = items.Single(item => item.RelativeName == "Launcher.lnk").Name;
        Console.WriteLine($"Catalog scan: {items.Count} rows, native handle delta {additionalHandles}; elapsed {elapsedMs:F1} ms (no GC={noGc}). Names: '{dotFolder}', '{projectFolder}', '{txt}', '{shortcut}'.");
        Require(dotFolder == ".config" && projectFolder == "Project.v2",
            "Folder display names must include leading and internal dots.");
        Require(shortcut == "Launcher", "A shortcut's visible name must keep hiding its explicit suffix.");
        Require(!noGc || additionalHandles < 16, "A catalog scan must not leave a native registry handle open per file.");

        foreach (bool showExtensions in new[] { true, false })
        {
            int preferenceReads = 0;
            IReadOnlyList<WidgetItem> named = storage.ReadItems(() => { preferenceReads++; return showExtensions; });
            Require(preferenceReads == 1 && named.Single(item => item.RelativeName == "paper-000.txt").Name ==
                (showExtensions ? "paper-000.txt" : "paper-000"), "Only one fresh preference snapshot should control every ordinary file in a scan.");
            Require(named.Single(item => item.RelativeName == ".config").Name == ".config" &&
                named.Single(item => item.RelativeName == "Project.v2").Name == "Project.v2" &&
                named.Single(item => item.RelativeName == "Launcher.lnk").Name == "Launcher",
                "Extension preferences must not alter folder names or expose shortcut suffixes.");
        }
        var foldersOnly = new StorageService(Path.Combine(root, "folders-only"));
        Directory.CreateDirectory(Path.Combine(foldersOnly.ItemsRoot, ".data"));
        Require(foldersOnly.ReadItems(() => throw new InvalidOperationException("Unused preference should stay unread.")).Single().Name == ".data",
            "A catalog without ordinary files does not need to query Explorer's preference.");
        Console.WriteLine("PASS catalog naming: folder dots preserved, TXT honors both extension preferences, shortcuts unchanged, 1 lookup per ordinary-file scan and 0 for folder-only.");

        var linked = new StorageService(Path.Combine(root, "linked-catalog"), createIfMissing: false);
        Require(linked.ReadCatalogItems() is null && linked.ReadItems().Count == 0,
            "The organizer catalog needs to detect an unavailable directory while legacy reads stay empty.");
        Directory.CreateDirectory(linked.ItemsRoot);
        Require(linked.ReadCatalogItems() is { Count: 0 },
            "An available, empty directory must yield a real empty catalog.");
    }

    private static async Task CheckDuplicateTransferSourcesAsync()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT")!;
        string source = Directory.CreateDirectory(Path.Combine(root, "repeat-source")).FullName;
        var copyStorage = new StorageService(Path.Combine(root, "repeat-copy"));
        var moveStorage = new StorageService(Path.Combine(root, "repeat-move"));
        string first = Path.Combine(source, "first.txt");
        string firstAlias = Path.Combine(source, ".", "first.txt");
        string later = Path.Combine(source, "later.txt");
        File.WriteAllText(first, "first payload");
        File.WriteAllText(later, "later payload");

        IReadOnlyList<TransferOutcome> copied = await copyStorage.CopyBatchAsync([first, firstAlias, later], null, CancellationToken.None);
        IReadOnlyList<TransferOutcome> moved = await moveStorage.ImportBatchAsync([first, first, later], null, CancellationToken.None);
        Console.WriteLine($"Repeated source: copy=[{string.Join(',', copied.Select(result => result.Status))}]; move=[{string.Join(',', moved.Select(result => result.Status))}]; later source remains={File.Exists(later)}.");
        Require(copied.Select(result => result.Status).SequenceEqual([TransferStatus.Copied, TransferStatus.Copied]) &&
            File.ReadAllText(Path.Combine(copyStorage.ItemsRoot, "first.txt")) == "first payload" &&
            File.ReadAllText(Path.Combine(copyStorage.ItemsRoot, "later.txt")) == "later payload" &&
            Directory.EnumerateFileSystemEntries(copyStorage.ItemsRoot).Count() == 2,
            "Equivalent file paths must produce one copy, then process the next distinct path.");
        Require(moved.Select(result => result.Status).SequenceEqual([TransferStatus.Moved, TransferStatus.Moved]) &&
            File.ReadAllText(Path.Combine(moveStorage.ItemsRoot, "first.txt")) == "first payload" &&
            File.ReadAllText(Path.Combine(moveStorage.ItemsRoot, "later.txt")) == "later payload" && !File.Exists(later),
            "A repeated move source must not stop subsequent distinct sources.");

        string current = Path.Combine(source, "current.txt");
        string unprocessed = Path.Combine(source, "unprocessed.txt");
        File.WriteAllText(current, "selected");
        File.WriteAllText(unprocessed, "leave this untouched");
        using var cancellation = new CancellationTokenSource();
        IReadOnlyList<TransferOutcome> stopped = await moveStorage.ImportBatchAsync([current, current, " ", unprocessed],
            new InlineTransferProgress(cancellation.Cancel), cancellation.Token);
        Require(stopped.Count == 2 && stopped[0].Status == TransferStatus.Moved &&
            stopped[1] is { Status: TransferStatus.Cancelled } remaining && remaining.SourcePath == unprocessed &&
            File.Exists(unprocessed) && !File.Exists(Path.Combine(moveStorage.ItemsRoot, "unprocessed.txt")),
            "Cancellation must report the next real source, preserve it and keep the first move.");

        string missing = Path.Combine(source, "missing.txt");
        try
        {
            await moveStorage.ImportBatchAsync([unprocessed, missing], null, CancellationToken.None);
            throw new InvalidOperationException("The batch unexpectedly accepted a missing source.");
        }
        catch (InvalidOperationException error) when (error.Message == AppStrings.Format("MissingItemFormat", "missing.txt")) { }
        Require(File.Exists(unprocessed), "Preflight must still reject invalid batches before moving any valid source.");
        Console.WriteLine("PASS repeated sources: one operation per normalized path; later files, cancellation outcome and preflight preserved.");
    }

    private static async Task CheckEarlyDropCompletionAsync()
    {
        int incoming = 0, mode = 0, reset = 0, complete = 0;
        var finishPresentation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task operation = IncomingDropOperation.RunAsync(() => complete++,
            () => { incoming++; return new Cleanup(() => incoming--); },
            () => { mode++; return new Cleanup(() => mode--); },
            seal =>
            {
                seal();
                seal();
                return finishPresentation.Task;
            }, () => reset++);
        Require(!operation.IsCompleted && incoming == 1 && mode == 1 && complete == 1,
            "A sealed drop must release its deferral once while presentation and both guards remain active.");
        finishPresentation.SetException(new IOException("expected presentation failure"));
        bool failed = false;
        try { await operation; }
        catch (IOException ex) when (ex.Message == "expected presentation failure") { failed = true; }
        Require(failed && incoming == 0 && mode == 0 && reset == 1 && complete == 1,
            "Presentation failure must release both guards and leave the deferral completed exactly once.");
    }

    private static async Task CheckDropTransfersAsync()
    {
        string root = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT") ??
            throw new InvalidOperationException("The drop checks require the isolated stability test directory.");
        string source = Directory.CreateDirectory(Path.Combine(root, "drop-source")).FullName;
        var storage = new StorageService(Path.Combine(root, "drop-destination"));
        string first = Path.Combine(source, "first.txt");
        string second = Path.Combine(source, "second.txt");
        File.WriteAllText(first, "first file");
        File.WriteAllText(second, "second file");
        using var cancellation = new CancellationTokenSource();
        string moved = Path.Combine(storage.ItemsRoot, "first.txt");
        IReadOnlyList<TransferOutcome> outcomes = await storage.ImportBatchAsync([first, second],
            new InlineTransferProgress(cancellation.Cancel), cancellation.Token);
        Require(outcomes.Count == 2 && outcomes[0] is { Status: TransferStatus.Moved } firstOutcome &&
            firstOutcome.DestinationPath == moved && outcomes[1] is { Status: TransferStatus.Cancelled } secondOutcome &&
            secondOutcome.SourcePath == second,
            "Batch cancellation must return both the completed move and the next cancelled item.");
        Require(!File.Exists(first) && File.ReadAllText(moved) == "first file" &&
            File.ReadAllText(second) == "second file" && !File.Exists(Path.Combine(storage.ItemsRoot, "second.txt")),
            "Partial cancellation must preserve the moved content and leave the unprocessed source in place.");
        Require(IncomingDropOperation.ResultOperation(DataPackageOperation.Move, DataPackageOperation.Move, outcomes) ==
            DataPackageOperation.None, "A partial transfer must not report Move to the drag source.");
        string? partialMove = IncomingDropOperation.DescribePartialCancellation(true, outcomes);
        Require(partialMove == AppStrings.Format("MovedItemsFormat", AppStrings.FormatItemCount(1)) + " " + AppStrings.Get("MoveCancelled"),
            "A partially cancelled move must report the one completed move and that remaining originals were preserved.");
        string firstCopy = Path.Combine(source, "first-copy.txt");
        string secondCopy = Path.Combine(source, "second-copy.txt");
        File.WriteAllText(firstCopy, "first copy");
        File.WriteAllText(secondCopy, "second copy");
        using var copyCancellation = new CancellationTokenSource();
        int chunks = 0;
        IReadOnlyList<TransferOutcome> copyOutcomes = await storage.CopyBatchAsync([firstCopy, secondCopy],
            new InlineTransferProgress(() => { if (++chunks == 2) copyCancellation.Cancel(); }), copyCancellation.Token);
        Require(copyOutcomes.Select(outcome => outcome.Status).SequenceEqual([TransferStatus.Copied, TransferStatus.Cancelled]) &&
            File.Exists(firstCopy) && File.Exists(secondCopy) && File.Exists(Path.Combine(storage.ItemsRoot, "first-copy.txt")) &&
            !File.Exists(Path.Combine(storage.ItemsRoot, "second-copy.txt")),
            "A cancelled copy must keep the completed destination and both source files.");
        Require(IncomingDropOperation.DescribePartialCancellation(false, copyOutcomes) ==
            AppStrings.Format("CopiedItemsFormat", AppStrings.FormatItemCount(1)) + " " + AppStrings.Get("CopyCancelled"),
            "The paste path must report the copied count for a partially cancelled copy.");
        Require(IncomingDropOperation.DescribePartialCancellation(true, [outcomes[1]]) is null &&
            IncomingDropOperation.DescribePartialCancellation(true, [outcomes[0]]) is null,
            "Only a cancellation with completed work needs the partial-transfer notice.");

        string executable = Path.Combine(source, "entry.exe");
        string existing = Path.Combine(storage.ItemsRoot, "entry.lnk");
        File.WriteAllText(executable, "inert shortcut target");
        File.WriteAllText(existing, "existing shortcut name");
        TransferOutcome shortcut = (await storage.ImportBatchAsync([executable], null, CancellationToken.None)).Single();
        Require(shortcut is { Status: TransferStatus.ShortcutCreated, DestinationPath: string destination } &&
            !destination.Equals(existing, StringComparison.OrdinalIgnoreCase) &&
            ShellLinkTarget.TryRead(destination, out string target, out _) &&
            target.Equals(executable, StringComparison.OrdinalIgnoreCase),
            "An executable drop must write a separately named Shell shortcut resolving to the original path.");
        Require(File.ReadAllText(executable) == "inert shortcut target" && File.ReadAllText(existing) == "existing shortcut name",
            "Shortcut creation must preserve the executable and the existing destination.");
        Require(IncomingDropOperation.DescribePartialCancellation(true, [shortcut, outcomes[1]]) ==
            AppStrings.Get("ShortcutCreated") + " " + AppStrings.Get("MoveCancelled"),
            "Creating a shortcut before cancellation must not be reported as moving the original executable.");
    }

    private static void CheckDropResult()
    {
        var move = DataPackageOperation.Move;
        var copy = DataPackageOperation.Copy;
        var link = DataPackageOperation.Link;
        var none = DataPackageOperation.None;
        var all = move | copy | link;
        (DataPackageOperation Requested, DataPackageOperation Allowed, TransferStatus[] Statuses, DataPackageOperation Expected)[] cases =
        [
            (move, all, [], none),
            (move, all, [TransferStatus.Moved], move),
            (move, all, [TransferStatus.ShortcutCreated], link),
            (move, move | copy, [TransferStatus.ShortcutCreated], copy),
            (move, move, [TransferStatus.ShortcutCreated], none),
            (copy, all, [TransferStatus.Copied], copy),
            (move, all, [TransferStatus.Moved, TransferStatus.ShortcutCreated], copy),
            (move, move, [TransferStatus.Moved, TransferStatus.ShortcutCreated], none),
            (move, all, [TransferStatus.Moved, TransferStatus.Failed], none),
            (move, all, [TransferStatus.Cancelled], none),
            (move, all, [TransferStatus.CopiedSourceRetained], none),
            (move, all, [TransferStatus.Retained], none)
        ];
        foreach (var sample in cases)
        {
            var outcomes = sample.Statuses.Select(status => new TransferOutcome("fixture-source", "fixture-destination", status, "")).ToArray();
            Require(IncomingDropOperation.ResultOperation(sample.Requested, sample.Allowed, outcomes) == sample.Expected,
                $"Actual drop result mismatch for {string.Join(',', sample.Statuses)} with allowed {sample.Allowed}.");
        }
    }

    internal static async Task LaunchAsync(string root)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<(ApartmentState Apartment, bool Background, int Thread)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callerThread = Environment.CurrentManagedThreadId;
        int calls = 0;
        using var service = new ShellLaunchService(_ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult((Thread.CurrentThread.GetApartmentState(), Thread.CurrentThread.IsBackground, Environment.CurrentManagedThreadId));
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Controlled launch was not released by the test.");
        });
        string path = Path.Combine(root, "held.exe");
        Task held = service.OpenAsync(path);
        try
        {
            var thread = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(thread.Apartment == ApartmentState.STA && thread.Background && thread.Thread != callerThread,
                "Shell work must use a background STA distinct from the calling thread.");
            Require(ReferenceEquals(held, service.OpenAsync(path.ToUpperInvariant())),
                "A duplicate path must return the exact pending Task while launch is held.");
            var queued = Enumerable.Range(1, 15).Select(index => service.OpenAsync(Path.Combine(root, $"queued-{index}.exe"))).ToArray();
            bool full = false;
            try { _ = service.OpenAsync(Path.Combine(root, "seventeenth.exe")); }
            catch (InvalidOperationException) { full = true; }
            Require(full && calls == 1, "Sixteen pending requests must bound the queue without executing queued work concurrently.");
            await Task.Run(service.Dispose).WaitAsync(TimeSpan.FromSeconds(1));
            Require(!held.IsCompleted && queued.All(task => task.IsCanceled),
                "Dispose must cancel queued work and return while the native-call substitute remains held.");
            release.Set();
            await held.WaitAsync(TimeSpan.FromSeconds(1));
            Require(calls == 1, "Disposed queued requests must never reach the launcher.");
        }
        finally
        {
            release.Set();
            await held.WaitAsync(TimeSpan.FromSeconds(1));
        }

        int attempts = 0;
        using var retryService = new ShellLaunchService(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("expected launcher failure");
        });
        bool failed = false;
        try { await retryService.OpenAsync(path).WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (IOException ex) when (ex.Message == "expected launcher failure") { failed = true; }
        await retryService.OpenAsync(path).WaitAsync(TimeSpan.FromSeconds(1));
        Require(failed && attempts == 2, "A failed launch must release path ownership so the user can retry.");
        Console.WriteLine("PASS --stability launch: background STA, exact Task deduplication, sixteen-request bound, failure retry and nonblocking disposal; injected launcher only, no software started.");
    }

    internal static async Task WatcherAsync()
    {
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int restarts = 0, refreshes = 0;
        using (var recovery = new WatcherRecovery((_, _) => delay.Task))
        {
            Task first = recovery.RequestAsync(() => { restarts++; return true; }, () => refreshes++);
            Task duplicate = recovery.RequestAsync(() => throw new InvalidOperationException("Duplicate restart used"),
                () => throw new InvalidOperationException("Duplicate refresh used"));
            Require(ReferenceEquals(first, duplicate) && refreshes == 1 && restarts == 0,
                "A notification burst must share one delayed recovery and one initial scan.");
            delay.SetResult();
            await first;
            Require(restarts == 1 && refreshes == 2, "Successful recreation must scan once after the restart.");
        }

        var delays = new List<TimeSpan>();
        restarts = 0;
        using (var recovery = new WatcherRecovery((duration, _) => { delays.Add(duration); return Task.CompletedTask; }))
        {
            await recovery.RequestAsync(() => { restarts++; return false; }, () => { });
            await recovery.RequestAsync(() => { restarts++; return true; }, () => { });
            Require(restarts == 4 && delays.Count == 4 && delays.Zip(delays.Skip(1)).All(pair => pair.Second > pair.First),
                "Repeated failure must stop after four increasing backoffs and reject another error burst.");
            recovery.HealthyChange();
            await recovery.RequestAsync(() => { restarts++; return true; }, () => { });
            Require(restarts == 5 && delays[^1] == delays[0], "A healthy event must reset the recovery budget and backoff.");
        }

        var staleDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken lifetime = default;
        restarts = 0;
        refreshes = 0;
        using (var recovery = new WatcherRecovery((_, token) => { lifetime = token; return staleDelay.Task; }))
        {
            Task pending = recovery.RequestAsync(() => { restarts++; return true; }, () => refreshes++);
            recovery.Dispose();
            Require(lifetime.IsCancellationRequested, "Closing must cancel the recovery lifetime.");
            staleDelay.SetResult(); // Simulate a delay that completes despite cancellation.
            await pending;
            await recovery.RequestAsync(() => { restarts++; return true; }, () => refreshes++);
            Require(restarts == 0 && refreshes == 1, "A stale continuation or later request must do no work after close.");
        }
        CheckWatcherCallbackWiring();
        CheckCatalogRemovalNotifications();
        Console.WriteLine("PASS --stability watcher: coalesced scan/restart, four bounded backoffs with healthy reset and stale completion after close; obsolete sender refresh wiring is source-only; controlled delays, no filesystem watcher or windows.");
    }

    private static void CheckCatalogRemovalNotifications()
    {
        WidgetItem[] original = Enumerable.Range(0, 32)
            .Select(index => new WidgetItem($"Item {index}", $"C:/Fixture/Item {index}", $"Item {index}", WidgetItemKind.File))
            .ToArray();
        var displayed = new ObservableCollection<WidgetItem>(original);
        var changes = new List<NotifyCollectionChangedAction>();
        displayed.CollectionChanged += (_, args) => changes.Add(args.Action);
        WidgetItem[] survivors = original.Skip(1).ToArray();

        CatalogCollectionSync.Apply(displayed, survivors);

        Require(changes.SequenceEqual(new[] { NotifyCollectionChangedAction.Remove }) &&
                displayed.Count == survivors.Length &&
                displayed.Zip(survivors, (item, expected) => ReferenceEquals(item, expected)).All(same => same),
            "Deleting the first file must emit one removal and retain each surviving item in order.");
    }

    private static void CheckWatcherCallbackWiring()
    {
        string main = File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "src", "TuckPane", "MainWindow.xaml.cs"));
        int start = main.IndexOf("private void Watcher_Changed(", StringComparison.Ordinal);
        int end = main.IndexOf("private async void WatcherDebounceTimer_Tick(", start, StringComparison.Ordinal);
        string changed = main[start..end];
        int callbackStart = changed.IndexOf("DispatcherQueue.TryEnqueue(() =>", StringComparison.Ordinal);
        int callbackEnd = changed.IndexOf("}))", callbackStart, StringComparison.Ordinal);
        string callback = changed[callbackStart..callbackEnd];
        Require(callback.Contains("if (_closing)", StringComparison.Ordinal) &&
                callback.Contains("if (ReferenceEquals(sender, _watcher)) _watcherRecovery.HealthyChange();", StringComparison.Ordinal) &&
                callback.Contains("_watcherDebounceTimer.Start();", StringComparison.Ordinal) &&
                !System.Text.RegularExpressions.Regex.IsMatch(callback, @"if\s*\([^\r\n]*sender[^\r\n]*\)[^\r\n]*return"),
            "Source-only: a queued obsolete sender must preserve the merged timer refresh; only the current sender resets recovery health.");
    }

    private sealed class InlineTransferProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public InlineTransferProgress(Action report) : this(_ => report()) { }
        public void Report(TransferProgress value) => report(value);
    }

    private sealed class Cleanup(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
