using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;

internal static class NoteSaveFailureChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuckPane-note-save-failure-" + Guid.NewGuid().ToString("N"));
        string? previousRoot = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT");
        Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", root);
        Directory.CreateDirectory(root);
        try
        {
            await CheckRenameAsync(Path.Combine(root, "rename"));
            Console.WriteLine("PASS note-save-failure: renamed note saves only to the new path.");
            await CheckInterleavingAsync(Path.Combine(root, "interleaving"));
            Console.WriteLine("PASS note-save-failure: active save, rename and queued save remain ordered.");
            foreach (string failure in new[] { "conflict", "persist", "rollback" })
                await CheckFailureAsync(Path.Combine(root, failure), failure);
            Console.WriteLine("PASS note-save-failure: conflict and persistence rollback preserve binding, content and save access. No GUI.");
            await CheckTodoRenameWaitsAndRollsBackAsync(Path.Combine(root, "todo-rename"));
            await CheckLegacyBackupRecoveryAsync(Path.Combine(root, "legacy-recovery"));
            Console.WriteLine("PASS legacy-note-recovery: migration preserves recoverable content and failed writes leave readable backups.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", previousRoot);
            string fullRoot = Path.GetFullPath(root);
            Require(Path.GetDirectoryName(fullRoot) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(fullRoot).StartsWith("TuckPane-note-save-failure-", StringComparison.Ordinal),
                "Refusing cleanup outside the isolated fixture directory.");
            Directory.Delete(fullRoot, recursive: true);
        }
    }

    private static async Task CheckLegacyBackupRecoveryAsync(string root)
    {
        string legacy = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
        string items = Directory.CreateDirectory(Path.Combine(root, "organizer")).FullName;
        var store = new NoteStore(legacy);
        const string backupHtml = "Recovered note before migration";
        const string backupJson = """{"Version":1,"Html":"Recovered note before migration"}""";
        var note = new NoteDefinition { Name = "Legacy backup", FontSize = 19, ShowRuledLines = true };
        string primary = Path.Combine(legacy, $"{note.Id:N}.json");
        await File.WriteAllTextAsync(primary, "null").WaitAsync(Timeout);
        await File.WriteAllTextAsync(primary + ".bak", backupJson).WaitAsync(Timeout);
        var organizer = new OrganizerDefinition
        {
            StorageAbsolutePath = items,
            Notes = [note],
            ItemOrder = [OrganizerNoteRules.ItemKey(note.Id)]
        };
        IReadOnlyDictionary<Guid, string> converted = await TuckPane.AppHost
            .MigrateLegacyOrganizerNotesAsync(organizer, store, () => Task.CompletedTask).WaitAsync(Timeout);
        Require(converted.TryGetValue(note.Id, out string? portablePath), "A valid legacy backup should migrate.");
        PortableNoteDocument portable = await store.LoadPortableAsync(portablePath!).WaitAsync(Timeout);
        Require(portable.Html == backupHtml && portable.FontSize == 19 && portable.ShowRuledLines,
            "Migration dropped the legacy backup body or note preferences.");
        Require(organizer.Notes.Count == 0 && organizer.ItemOrder.SequenceEqual([Path.GetFileName(portablePath)]),
            "The organizer should point to the recovered portable note after migration.");

        Guid lockedId = Guid.NewGuid();
        string lockedPath = Path.Combine(legacy, $"{lockedId:N}.json");
        await File.WriteAllTextAsync(lockedPath, "{").WaitAsync(Timeout);
        await File.WriteAllTextAsync(lockedPath + ".bak", backupJson).WaitAsync(Timeout);
        var latest = new NoteDocument { Html = "Save after unlock" };
        bool replaceFailed = false;
        using (var lease = File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { await store.SaveAsync(lockedId, latest).WaitAsync(Timeout); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { replaceFailed = true; }
        }
        Require(replaceFailed && (await store.LoadAsync(lockedId).WaitAsync(Timeout)).Html == backupHtml,
            "A failed primary replacement destroyed the valid backup.");
        Require(!Directory.EnumerateFiles(legacy, "*.tmp").Any(), "The failed legacy save left temporary files.");
        await store.SaveAsync(lockedId, latest).WaitAsync(Timeout);
        Require((await store.LoadAsync(lockedId).WaitAsync(Timeout)).Html == latest.Html &&
                await File.ReadAllTextAsync(lockedPath + ".bak").WaitAsync(Timeout) == backupJson,
            "Retry should save the latest body and retain the valid recovery backup.");
    }

    private static async Task CheckTodoRenameWaitsAndRollsBackAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new NoteStore(root);
        var draft = new PortableTodoDocument { FontSize = 14 };
        string source = await store.CreateTodoAsync(root, "Task file", draft);
        string target = Path.Combine(root, "Renamed task file.tucktodo");
        string bound = source;
        using var windowSaveGate = new SemaphoreSlim(1, 1);
        var saveStarted = Signal();
        var finishSave = Signal();
        async Task WriteAsync(double fontSize)
        {
            await windowSaveGate.WaitAsync();
            try
            {
                string writePath = bound;
                draft.FontSize = fontSize;
                saveStarted.TrySetResult();
                await finishSave.Task;
                await store.SaveTodoAsync(writePath, draft);
            }
            finally { windowSaveGate.Release(); }
        }

        Task activeSave = WriteAsync(19);
        Task? rename = null;
        var persistenceFailure = new IOException("Injected organizer-state write failure");
        var rekeys = new List<(string From, string To)>();
        try
        {
            await saveStarted.Task.WaitAsync(Timeout);
            rename = NoteRenameTransaction.RenameAsync(source, target, () => windowSaveGate.WaitAsync(),
                () => windowSaveGate.Release(), (oldPath, newPath) => rekeys.Add((oldPath, newPath)),
                newPath => bound = newPath, () => Task.FromException(persistenceFailure));
            Require(!rename.IsCompleted && File.Exists(source) && !File.Exists(target),
                "Todo rename must wait before moving a file with an active save.");
            finishSave.SetResult();
            await activeSave.WaitAsync(Timeout);
            try
            {
                await rename.WaitAsync(Timeout);
                throw new InvalidOperationException("Todo rename unexpectedly ignored the persistence failure.");
            }
            catch (IOException error) when (ReferenceEquals(error, persistenceFailure)) { }
            Require(bound == source && rekeys.SequenceEqual(new[] { (source, target), (target, source) }) &&
                File.Exists(source) && !File.Exists(target) && (await store.LoadTodoAsync(source)).FontSize == 19,
                "Rollback must restore the Todo name and preserve the completed draft write.");
            await WriteAsync(21).WaitAsync(Timeout);
            Require((await store.LoadTodoAsync(source)).FontSize == 21,
                "A later autosave must use the original path after rollback.");
        }
        finally
        {
            finishSave.TrySetResult();
            await activeSave.WaitAsync(Timeout);
            if (rename is not null)
            {
                try { await rename.WaitAsync(Timeout); }
                catch (IOException error) when (ReferenceEquals(error, persistenceFailure)) { }
            }
        }

        string host = File.ReadAllText(Path.Combine("src", "TuckPane", "AppHost.cs"));
        int start = host.IndexOf("Task<string> RenameExternalTodoAsync", StringComparison.Ordinal);
        int end = host.IndexOf("void RebindPortableWindowAfterMove", StringComparison.Ordinal);
        Require(start >= 0 && end > start &&
            host[start..end].Contains("window?.BeginDirectoryRenameAsync()", StringComparison.Ordinal) &&
            host[start..end].Contains("window?.EndDirectoryRename()", StringComparison.Ordinal),
            "The real Todo rename entry point must hold its editor save gate around the move.");
        Console.WriteLine("PASS todo rename: waits for an active document write, rolls back name and indexing, and preserves subsequent autosave.");
    }

    private static async Task CheckRenameAsync(string root)
    {
        Fixture fixture = await Fixture.CreateAsync(root);
        await fixture.RenameAsync().WaitAsync(Timeout);
        fixture.Text = "edited after rename";
        await fixture.Sequence.SaveAsync(false).WaitAsync(Timeout);
        fixture.RequireBinding(fixture.Target);
        Require(!File.Exists(fixture.Source), "Saving after rename recreated the old note path.");
        await fixture.RequireContentAsync(fixture.Target, fixture.Text);
        fixture.RequireNoTemporaryFiles();
    }

    private static async Task CheckInterleavingAsync(string root)
    {
        Fixture fixture = await Fixture.CreateAsync(root);
        var firstWriteStarted = Signal();
        var releaseFirstWrite = Signal();
        var renameStarted = Signal();
        var renameHeld = Signal();
        var releaseRename = Signal();
        int writes = 0;
        fixture.BeforeWrite = async () =>
        {
            if (++writes != 1) return;
            firstWriteStarted.SetResult();
            await releaseFirstWrite.Task;
        };
        fixture.BeforeBegin = () => renameStarted.SetResult();
        fixture.AfterBegin = async () =>
        {
            renameHeld.SetResult();
            await releaseRename.Task;
        };
        Task active = fixture.Sequence.SaveAsync(false);
        Task? rename = null;
        Task? queued = null;
        try
        {
            await firstWriteStarted.Task.WaitAsync(Timeout);
            rename = fixture.RenameAsync();
            await renameStarted.Task.WaitAsync(Timeout);
            Require(!rename.IsCompleted && File.Exists(fixture.Source) && !File.Exists(fixture.Target),
                "Rename moved the note before the in-flight save completed.");
            releaseFirstWrite.SetResult();
            await renameHeld.Task.WaitAsync(Timeout);
            fixture.Text = "latest queued edit";
            queued = fixture.Sequence.SaveAsync(false);
            Require(!queued.IsCompleted && writes == 2, "Queued save bypassed the rename hold.");
            releaseRename.SetResult();
            await Task.WhenAll(active, rename, queued).WaitAsync(Timeout);
            fixture.RequireBinding(fixture.Target);
            Require(fixture.WrittenPaths.SequenceEqual(new[] { fixture.Source, fixture.Source, fixture.Target }),
                "A queued save captured the stale path before rename completed.");
            Require(!File.Exists(fixture.Source), "An interleaved save recreated the old path.");
            await fixture.RequireContentAsync(fixture.Target, fixture.Text);
            fixture.RequireNoTemporaryFiles();
        }
        finally
        {
            releaseFirstWrite.TrySetResult();
            releaseRename.TrySetResult();
            // Release fixture barriers even when an assertion fails; never drive a real window.
        }
    }

    private static async Task CheckFailureAsync(string root, string failure)
    {
        Fixture fixture = await Fixture.CreateAsync(root);
        byte[]? conflictBytes = null;
        if (failure == "conflict")
        {
            await File.WriteAllTextAsync(fixture.Target, "existing destination");
            conflictBytes = await File.ReadAllBytesAsync(fixture.Target);
        }
        int persistCalls = 0;
        fixture.Persist = async () =>
        {
            if (failure == "conflict" || ++persistCalls != 1) return;
            if (failure == "rollback") await File.WriteAllTextAsync(fixture.Source, "do not overwrite");
            throw new IOException("Injected state persistence failure.");
        };
        Exception? error = null;
        try { await fixture.RenameAsync().WaitAsync(Timeout); }
        catch (Exception ex) when (ex is not TimeoutException) { error = ex; }
        Require(error is not null, $"The {failure} fixture unexpectedly succeeded.");
        string expectedPath = failure == "rollback" ? fixture.Target : fixture.Source;
        fixture.RequireBinding(expectedPath);
        await fixture.RequireContentAsync(expectedPath, "original");
        if (failure == "rollback")
        {
            Require(error is IOException { InnerException: AggregateException },
                "Rollback failure did not retain both errors in an IOException.");
            Require(await File.ReadAllTextAsync(fixture.Source) == "do not overwrite", "Rollback overwrote the old-path occupant.");
        }
        else if (failure == "conflict")
            Require((await File.ReadAllBytesAsync(fixture.Target)).SequenceEqual(conflictBytes!), "Rename replaced the conflicting target.");
        else
            Require(!File.Exists(fixture.Target), "Successful rollback left the renamed file behind.");
        fixture.Text = "saved after failure";
        await fixture.Sequence.SaveAsync(false).WaitAsync(Timeout);
        await fixture.RequireContentAsync(expectedPath, fixture.Text);
        if (failure == "rollback")
            Require(await File.ReadAllTextAsync(fixture.Source) == "do not overwrite", "Post-failure save used the occupied old path.");
        fixture.RequireNoTemporaryFiles();
    }

    private sealed class Fixture
    {
        private readonly NoteStore _store;
        private readonly HashSet<string> _index = new(StringComparer.OrdinalIgnoreCase);
        private string _boundPath;
        private string _title;
        internal string Source { get; }
        internal string Target { get; }
        internal string Text = "original";
        internal readonly List<string> WrittenPaths = [];
        internal readonly NoteSaveSequence Sequence;
        internal Func<Task> BeforeWrite = () => Task.CompletedTask;
        internal Action BeforeBegin = () => { };
        internal Func<Task> AfterBegin = () => Task.CompletedTask;
        internal Func<Task> Persist = () => Task.CompletedTask;

        private Fixture(string root, NoteStore store, string source)
        {
            _store = store;
            Source = _boundPath = source;
            Target = Path.Combine(root, "renamed.tucknote");
            _title = Path.GetFileNameWithoutExtension(source);
            _index.Add(source);
            Sequence = new NoteSaveSequence(_ => Task.CompletedTask, () =>
            {
                string capturedPath = _boundPath;
                var snapshot = new PortableNoteDocument { Html = Text };
                return async () =>
                {
                    await BeforeWrite();
                    await _store.SavePortableAsync(capturedPath, snapshot);
                    WrittenPaths.Add(capturedPath);
                };
            });
        }

        internal static async Task<Fixture> CreateAsync(string root)
        {
            Directory.CreateDirectory(root);
            var store = new NoteStore(Path.Combine(root, "legacy"));
            string source = await store.CreatePortableAsync(root, "original", new PortableNoteDocument { Html = "original" });
            return new Fixture(root, store, source);
        }

        internal Task RenameAsync() => NoteRenameTransaction.RenameAsync(Source, Target,
            async () => { BeforeBegin(); await Sequence.SaveAsync(true, true); await AfterBegin(); },
            Sequence.EndDirectoryRename,
            (from, to) => { _index.Remove(from); _index.Add(to); },
            path => { _boundPath = path; _title = Path.GetFileNameWithoutExtension(path); },
            () => Persist());

        internal void RequireBinding(string expected) => Require(_boundPath == expected &&
            _title == Path.GetFileNameWithoutExtension(expected) && _index.SetEquals([expected]),
            "The save path, title and open-note index diverged.");
        internal async Task RequireContentAsync(string path, string expected) =>
            Require((await _store.LoadPortableAsync(path)).Html == expected, "The saved note content diverged.");
        internal void RequireNoTemporaryFiles() => Require(!Directory.EnumerateFiles(Path.GetDirectoryName(Source)!, "*.tmp").Any(),
            "The rename/save operation left a temporary file behind.");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
