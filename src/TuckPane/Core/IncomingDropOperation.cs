using TuckPane.Models;
using TuckPane.Services;
using Windows.ApplicationModel.DataTransfer;

namespace TuckPane.Core;

internal static class IncomingDropOperation
{
    internal static DataPackageOperation ResultOperation(DataPackageOperation requested, DataPackageOperation allowed,
        IReadOnlyList<TransferOutcome> outcomes)
    {
        if (outcomes.Count == 0 || outcomes.Any(x => x.Status is not (TransferStatus.Moved or TransferStatus.Copied or TransferStatus.ShortcutCreated)))
            return DataPackageOperation.None;
        if (outcomes.All(x => x.Status == TransferStatus.ShortcutCreated) && allowed.HasFlag(DataPackageOperation.Link))
            return DataPackageOperation.Link;
        if (requested == DataPackageOperation.Move && outcomes.All(x => x.Status == TransferStatus.Moved))
            return DataPackageOperation.Move;
        // Never ask the source to delete an executable for which only a shortcut was created.
        return allowed.HasFlag(DataPackageOperation.Copy) ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    internal static string? DescribePartialCancellation(bool move, IReadOnlyList<TransferOutcome> outcomes)
    {
        if (!outcomes.Any(outcome => outcome.Status == TransferStatus.Cancelled)) return null;
        TransferStatus completedStatus = move ? TransferStatus.Moved : TransferStatus.Copied;
        int completed = outcomes.Count(outcome => outcome.Status == completedStatus);
        bool shortcutsCreated = outcomes.Any(outcome => outcome.Status == TransferStatus.ShortcutCreated);
        if (completed == 0 && !shortcutsCreated) return null;

        var messages = new List<string>(3);
        if (completed > 0)
            messages.Add(AppStrings.Format(move ? "MovedItemsFormat" : "CopiedItemsFormat", AppStrings.FormatItemCount(completed)));
        if (shortcutsCreated) messages.Add(AppStrings.Get("ShortcutCreated"));
        messages.Add(AppStrings.Get(move ? "MoveCancelled" : "CopyCancelled"));
        return string.Join(' ', messages);
    }

    internal static async Task RunAsync(Action complete, Func<IDisposable> holdIncoming,
        Func<IDisposable> holdMode, Func<Action, Task> action, Action reset)
    {
        bool completed = false;
        void FinishDeferral()
        {
            if (completed) return;
            completed = true;
            try { reset(); }
            finally { complete(); }
        }

        try
        {
            using var incoming = holdIncoming();
            using var mode = holdMode();
            await action(FinishDeferral);
        }
        finally
        {
            FinishDeferral();
        }
    }
}
