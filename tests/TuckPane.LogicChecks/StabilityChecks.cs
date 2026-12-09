using System.Text;
using System.Text.Json;
using TuckPane.Models;
using TuckPane.Services;

internal static class StabilityChecks
{
    internal static async Task RunAsync(string area)
    {
        string root = Path.Combine(Path.GetTempPath(), "TuckPane-stability-" + Guid.NewGuid().ToString("N"));
        string? previousRoot = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", root);
        try
        {
            switch (area)
            {
                case "queue":
                    await CheckQueueAsync();
                    break;
                case "storage":
                    StabilityStorageChecks.Run(root);
                    await CheckStateSnapshotAsync(root);
                    await CheckRecoveredBackupAsync(root);
                    await CheckUnrecognizedStateAsync(root);
                    Console.WriteLine("PASS --stability storage: copy cleanup, UTF-8 state bytes, backup and reload; isolated files, no GUI.");
                    break;
                case "lifecycle":
                    await StabilityLifecycleChecks.RunAsync();
                    break;
                case "drop":
                    await StabilityInteractionChecks.DropAsync();
                    break;
                case "launch":
                    await StabilityInteractionChecks.LaunchAsync(root);
                    break;
                case "watcher":
                    await StabilityInteractionChecks.WatcherAsync();
                    break;
                case "diagnostics":
                    await StabilityDiagnosticChecks.RunAsync(root);
                    break;
                case "diagnostics-limits":
                    await StabilityDiagnosticLimitChecks.RunAsync(root);
                    break;
                default:
                    throw new ArgumentException($"Unknown stability area: {area}.");
            }
        }
        finally
        {
            try
            {
                // Drain all writes while the application still points at this isolated root.
                await AppLogger.FlushAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", previousRoot);
                string fullRoot = Path.GetFullPath(root);
                string expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.Equals(Path.GetDirectoryName(fullRoot), expectedParent, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(fullRoot).StartsWith("TuckPane-stability-", StringComparison.Ordinal))
                    throw new InvalidOperationException("Refusing cleanup outside the isolated stability test directory.");
                Directory.Delete(fullRoot, recursive: true);
            }
        }
    }

    private static async Task CheckStateSnapshotAsync(string root)
    {
        string path = Path.Combine(root, "utf8-state.json");
        var store = new StateStore(path);
        var organizer = new OrganizerDefinition
        {
            Name = "收纳窗 🎛️",
            StorageRelativePath = "Utf8",
            ItemOrder = ["文件_日本語.txt", "Résumé.md"]
        };
        var state = new AppStateV2 { Organizers = [organizer] };
        var legacyOptions = new JsonSerializerOptions { WriteIndented = true };

        await store.SaveAsync(state);
        byte[] original = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, legacyOptions));
        byte[] written = await File.ReadAllBytesAsync(path);
        if (!original.AsSpan().SequenceEqual(written))
            throw new InvalidOperationException("Saving directly as UTF-8 must keep the existing state bytes.");

        organizer.Name = "新名称 – Layout";
        await store.SaveAsync(state);
        byte[] backup = await File.ReadAllBytesAsync(path + ".bak");
        AppStateV2 reloaded = await new StateStore(path).LoadAsync();
        if (!backup.AsSpan().SequenceEqual(original) || reloaded.Organizers.Single().Name != organizer.Name ||
            !reloaded.Organizers.Single().ItemOrder.SequenceEqual(organizer.ItemOrder))
            throw new InvalidOperationException("The second snapshot must preserve the prior backup and reload losslessly.");

        string utf16Path = Path.Combine(root, "utf16-state.json");
        await File.WriteAllTextAsync(utf16Path, JsonSerializer.Serialize(state, legacyOptions), Encoding.Unicode);
        AppStateV2 fromUtf16 = await new StateStore(utf16Path).LoadAsync();
        if (fromUtf16.Organizers.Single().Name != organizer.Name ||
            !fromUtf16.Organizers.Single().ItemOrder.SequenceEqual(organizer.ItemOrder))
            throw new InvalidOperationException("An existing state file saved with a UTF-16 BOM must still load losslessly.");
    }

    private static async Task CheckRecoveredBackupAsync(string root)
    {
        string path = Path.Combine(root, "recovery-state.json");
        string backupPath = path + ".bak";
        var original = new AppStateV2
        {
            Organizers = [new OrganizerDefinition { Name = "Last known good", StorageRelativePath = "Recover" }]
        };
        var initialStore = new StateStore(path);
        await initialStore.SaveAsync(original);
        byte[] good = await File.ReadAllBytesAsync(path);
        File.Copy(path, backupPath);
        await File.WriteAllTextAsync(path, "{\"SchemaVersion\":16,\"Organizers\":[");

        var recoveryStore = new StateStore(path);
        AppStateV2 recovered = await recoveryStore.LoadAsync();
        if (recovered.Organizers.Single().Name != "Last known good")
            throw new InvalidOperationException("The test could not recover the isolated backup.");
        recovered.Organizers[0].Name = "After recovery";
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool failed = false;
            try { await recoveryStore.SaveAsync(recovered); }
            catch (IOException) { failed = true; }
            catch (UnauthorizedAccessException) { failed = true; }
            if (!failed) throw new InvalidOperationException("The primary state fixture did not hold the replacement lock.");
        }
        byte[] afterRejectedSave = await File.ReadAllBytesAsync(backupPath);
        Console.WriteLine($"Recovered backup bytes: before {good.Length}, after rejected save {afterRejectedSave.Length}.");
        if (!afterRejectedSave.AsSpan().SequenceEqual(good))
            throw new InvalidOperationException("The only usable backup was overwritten by a corrupt primary during a rejected save.");
        if ((await new StateStore(path).LoadAsync()).Organizers.Single().Name != "Last known good")
            throw new InvalidOperationException("A second launch must still recover the original valid backup.");

        await recoveryStore.SaveAsync(recovered);
        byte[] afterRetry = await File.ReadAllBytesAsync(backupPath);
        if (!afterRetry.AsSpan().SequenceEqual(good) ||
            (await new StateStore(path).LoadAsync()).Organizers.Single().Name != "After recovery")
            throw new InvalidOperationException("Retry must repair the primary while retaining the original valid backup.");
        recovered.Organizers[0].Name = "Later change";
        await recoveryStore.SaveAsync(recovered);
        if ((await new StateStore(backupPath).LoadAsync()).Organizers.Single().Name != "After recovery")
            throw new InvalidOperationException("After primary repair, the next successful save must rotate a valid backup.");
    }

    private static async Task CheckUnrecognizedStateAsync(string root)
    {
        string path = Path.Combine(root, "unrecognized-state.json");
        string backupPath = path + ".bak";
        await new StateStore(path).SaveAsync(new AppStateV2
        {
            Organizers = [new OrganizerDefinition { Name = "Original layout", ItemOrder = ["Order.txt"] }]
        });
        File.Copy(path, backupPath);
        string goodBackup = await File.ReadAllTextAsync(backupPath);
        foreach (string raw in new[] { "{}", """{"unrelated":true}""" })
        {
            await File.WriteAllTextAsync(path, raw);
            var store = new StateStore(path);
            AppStateV2 loaded = await store.LoadAsync();
            OrganizerDefinition recovered = loaded.Organizers.Single();
            if (recovered.Name != "Original layout" || !recovered.ItemOrder.SequenceEqual(["Order.txt"]) ||
                await File.ReadAllTextAsync(path) != raw || await File.ReadAllTextAsync(backupPath) != goodBackup)
            {
                throw new InvalidOperationException("An unrecognized state file must not migrate or overwrite the usable backup.");
            }

            await store.SaveAsync(loaded);
            if (await File.ReadAllTextAsync(backupPath) != goodBackup)
                throw new InvalidOperationException("Repair must retain the usable backup.");
        }
    }

    private static async Task CheckQueueAsync()
    {
        var failures = new List<string>();
        void Require(bool condition, string message)
        {
            if (!condition) failures.Add(message);
        }

        var startQueue = new TransferQueue();
        startQueue.StateChanged += (_, _) =>
        {
            if (startQueue.IsActive) throw new InvalidOperationException("expected start observer failure");
        };
        try { await startQueue.RunAsync(_ => Task.FromResult(17)); }
        catch (InvalidOperationException ex) when (ex.Message == "expected start observer failure") { }
        Require(!startQueue.IsActive && startQueue.WaitForIdleAsync().IsCompletedSuccessfully,
            "A start observer exception must not leak pending work or leave the idle signal incomplete.");

        var finishQueue = new TransferQueue();
        finishQueue.StateChanged += (_, _) =>
        {
            if (!finishQueue.IsActive) throw new InvalidOperationException("expected finish observer failure");
        };
        int? result = null;
        Exception? completionError = null;
        try { result = await finishQueue.RunAsync(_ => Task.FromResult(23)); }
        catch (Exception ex) { completionError = ex; }
        Require(result == 23 && completionError is null,
            "A finish observer exception must not replace the successful operation result.");
        Require(!finishQueue.IsActive && finishQueue.WaitForIdleAsync().IsCompletedSuccessfully,
            "The queue must be idle after the operation even when the finish observer throws.");

        if (failures.Count > 0)
        {
            foreach (string failure in failures) Console.Error.WriteLine("FAIL --stability queue: " + failure);
            throw new InvalidOperationException($"Stability queue checks failed: {failures.Count}.");
        }
        Console.WriteLine("PASS --stability queue: start notification cleanup and finish notification result preservation; no GUI or input automation.");
    }
}
