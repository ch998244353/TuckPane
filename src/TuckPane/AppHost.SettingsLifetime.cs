using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using TuckPane.Models;
using TuckPane.Services;
using WinRT.Interop;

namespace TuckPane;

public sealed partial class AppHost
{
    private Window? _residentOwner;
    private Guid? _pendingSettingsSelection;
    private DispatcherQueueTimer? _standaloneDockSaveTimer;
    private Task<bool>? _standaloneDockSave;
    private OwnedDialogWindow? _standaloneDockWarning;

    internal IntPtr ResidentOwnerHwnd { get; private set; }

    private void InitializeResidentOwner()
    {
        _residentOwner = new Window { Title = AppStrings.Get("AppTitle") };
        ResidentOwnerHwnd = WindowNative.GetWindowHandle(_residentOwner);
        if (ResidentOwnerHwnd == IntPtr.Zero) throw new InvalidOperationException("The Windows tray owner has no handle.");
        _residentOwner.AppWindow.IsShownInSwitchers = false;
    }

    private ConsoleWindow EnsureSettingsWindow()
    {
        if (Console is { } existing) return existing;
        ConsoleWindow? created = null;
        try
        {
            created = new ConsoleWindow(this);
            created.InitializeHostWindow();
            created.RefreshAll(_pendingSettingsSelection);
            _pendingSettingsSelection = null;
            Console = created;
            return created;
        }
        catch
        {
            if (created is not null)
            {
                try { created.ClosePermanently(); }
                catch (Exception ex) { AppLogger.Error("Failed to release the Settings window.", ex); }
            }
            throw;
        }
    }

    private void RefreshLoadedSettings(Guid? id = null)
    {
        if (Console is { } settings) settings.RefreshAll(id);
        else if (id.HasValue) _pendingSettingsSelection = id;
    }

    private void ShowSettingsWindow(Guid? organizerId)
    {
        if (IsPreparingUpdate) return;
        try
        {
            EnsureSettingsWindow().ShowAndActivate(organizerId);
        }
        catch (Exception ex)
        {
            AppLogger.Error("打开设置失败。", ex);
            ReportOperationError("TuckPane", ex.Message, ResidentOwnerHwnd);
        }
    }

    private Task<bool> ConfirmCancelActiveTransferForExitAsync()
    {
        if (Console is { CanShowExitConfirmation: true } settings)
            return settings.ConfirmCancelTransferAndExitAsync();

        return OwnedDialogWindow.ShowConfirmationAsync(
            ResidentOwnerHwnd,
            DisplayPlacementService.GetDisplay(State.ConsolePlacement?.MonitorDevice),
            this,
            AppStrings.Get("FilesMovingTitle"),
            AppStrings.Get("FilesMovingMessage"),
            AppStrings.Get("CancelTransferAndExit"),
            AppStrings.Get("ContinueWaiting"),
            cancelByDefault: true);
    }

    internal void SetDockSizeFromWheel(MainWindow window, double size)
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive) return;
        if (Console is { } settings)
        {
            settings.SetDockSize(window.OrganizerId, size);
            return;
        }
        if (State.Organizers.FirstOrDefault(item => item.Id == window.OrganizerId) is not { PlacementMode: OrganizerPlacementMode.Dock } dock ||
            !DockSettings.Apply(dock, dock.DockOrientation, size, dock.DockSpacingFactor, retryOnFailure: true)) return;
        window.ApplyDefinition(OrganizerVisualChange.Layout);
        if (_standaloneDockSaveTimer is null)
        {
            _standaloneDockSaveTimer = _dispatcher.CreateTimer();
            _standaloneDockSaveTimer.IsRepeating = false;
            _standaloneDockSaveTimer.Interval = TimeSpan.FromMilliseconds(400);
            _standaloneDockSaveTimer.Tick += (_, _) => _standaloneDockSave = SaveStandaloneDockChangesAsync();
        }
        _standaloneDockSaveTimer.Stop();
        _standaloneDockSaveTimer.Start();
    }

    private async Task<bool> SaveStandaloneDockChangesAsync()
    {
        if (!DockSettings.HasPendingRetryableChanges) return true;
        try
        {
            await SaveStateAsync();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("保存 Dock 设置失败。", ex);
            if (!_feedbackDisposed && !_exitPreparation.IsActive)
                _ = ShowStandaloneDockWarningAsync("TuckPane", AppStrings.Get("SaveConfigurationError"));
            return false;
        }
    }

    private async Task<bool> FlushStandaloneDockChangesAsync()
    {
        _standaloneDockSaveTimer?.Stop();
        Task<bool>? running = _standaloneDockSave;
        _standaloneDockSave = null;
        if (running is { IsCompleted: false } && !await running)
            return !DockSettings.HasPendingRetryableChanges;
        return await SaveStandaloneDockChangesAsync();
    }

    private async Task ShowStandaloneDockWarningAsync(string title, string message)
    {
        if (_feedbackDisposed || _standaloneDockWarning is not null || ResidentOwnerHwnd == IntPtr.Zero) return;
        try
        {
            var warning = OwnedDialogWindow.CreateMessage(
                ResidentOwnerHwnd, DisplayPlacementService.GetDisplay(State.ConsolePlacement?.MonitorDevice),
                this, title, message, AppStrings.Get("OrganizerCreationAcknowledge"));
            _standaloneDockWarning = warning;
            await warning.ShowAsync();
        }
        catch (Exception ex) { AppLogger.Error("无法显示 Dock 保存错误。", ex); }
        finally { _standaloneDockWarning = null; }
    }

    private async Task DismissStandaloneDockWarningAsync()
    {
        if (_standaloneDockWarning is not { } warning) return;
        warning.Dismiss();
        await warning.Completion;
    }

    internal void ReclaimConsoleWindow(ConsoleWindow window)
    {
        if (!ReferenceEquals(Console, window) || IsPreparingUpdate || _exitPreparation.IsActive || TransferQueue.IsActive)
            return;
        _pendingSettingsSelection = window.SelectedOrganizerId;
        Console = null;
        window.ClosePermanently();
        AppLogger.Lifecycle("settings-reclaimed-idle");
    }

    private void CloseSettingsAndResidentOwner()
    {
        _standaloneDockSaveTimer?.Stop();
        _standaloneDockWarning?.Dismiss();
        Console?.ClosePermanently();
        Console = null;
        _residentOwner?.Close();
        _residentOwner = null;
        ResidentOwnerHwnd = IntPtr.Zero;
    }
}
