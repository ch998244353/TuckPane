using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TuckPane;

public sealed partial class MainWindow
{
    private bool _keyboardNavigation;
    private TaskCompletionSource? _keyboardContextClosed;

    private async void KeyboardNavigationMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _animating || _keyboardNavigation || _keyboardContextClosed is not null || _desktopLayer is null) return;
        if (_definition.PlacementMode == Models.OrganizerPlacementMode.Station && _items.Count == 0) return;
        _keyboardNavigation = true;
        _overlayOpenCount++;
        TaskCompletionSource? menuClosed = _contextMenuActivated
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        _keyboardContextClosed = menuClosed;
        await RunSafelyAsync(async () =>
        {
            try
            {
                // Move focus after the flyout has finished restoring its own focus.
                if (menuClosed is not null) await menuClosed.Task.WaitAsync(_windowLifetime.Token);
                else await Task.Yield();
                if (!_keyboardNavigation) return;
                if (!_expanded) await ExpandAsync();
                if (!_keyboardNavigation || _closing || !_expanded)
                {
                    EndKeyboardNavigation();
                    return;
                }

                _desktopLayer.SetInputActivation(true);
                Activated += KeyboardNavigation_Activated;
                ItemsRepeater.UpdateLayout();
                if (FocusManager.FindFirstFocusableElement(ItemsRepeater) is UIElement item &&
                    item.Focus(FocusState.Keyboard)) return;

                if (!CollapseButton.Focus(FocusState.Keyboard) && !DockEmptyAddButton.Focus(FocusState.Keyboard))
                    EndKeyboardNavigation();
            }
            catch
            {
                EndKeyboardNavigation();
                throw;
            }
            finally
            {
                if (ReferenceEquals(_keyboardContextClosed, menuClosed)) _keyboardContextClosed = null;
            }
        }, "键盘操作启动失败");
    }

    private async void ItemHost_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_keyboardNavigation || e.Handled || !HoverViewportVisible ||
            sender is not Border host || !ReferenceEquals(FocusManager.GetFocusedElement(host.XamlRoot), host)) return;

        bool horizontalDock = IsDock && _definition.DockOrientation == Models.DockOrientation.Horizontal;
        VirtualKey previousKey = horizontalDock ? VirtualKey.Left : VirtualKey.Up;
        VirtualKey nextKey = horizontalDock ? VirtualKey.Right : VirtualKey.Down;
        if ((IsCompactList || IsDock) && (e.Key == previousKey || e.Key == nextKey))
        {
            e.Handled = true;
            if (!TryGetRealizedItemIndex(host, out int index)) return;
            int next = index + (e.Key == previousKey ? -1 : 1);
            if (next < 0 || next >= _items.Count) return;

            UIElement? target = ItemsRepeater.TryGetElement(next);
            if (target is null)
            {
                target = ItemsRepeater.GetOrCreateElement(next);
                target.UpdateLayout();
            }
            _ = target.Focus(FocusState.Keyboard);
            return;
        }

        if (e.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown || !TryGetRealizedItemIndex(host, out _)) return;
        EndKeyboardNavigation(clearItemFocus: true);
        await RunSafelyAsync(() => OpenTaggedItemAsync(host), "打开项目失败");
    }

    private void KeyboardNavigation_Activated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) EndKeyboardNavigation();
    }

    private void EndKeyboardNavigationOnPress(object sender, PointerRoutedEventArgs e) => EndKeyboardNavigation();

    private void EndKeyboardNavigation(bool clearItemFocus = false)
    {
        if (!_keyboardNavigation) return;
        _keyboardNavigation = false;
        _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
        _ordinaryOutsideSince = 0;
        ResetStationPointerDelay();
        _keyboardContextClosed?.TrySetResult();
        Activated -= KeyboardNavigation_Activated;
        if (clearItemFocus && !_closing) WindowRoot.Focus(FocusState.Programmatic);
        if (!_closing && !_contextMenuActivated && !_addingItem && !_organizerTitleEdit.IsBusy && _fileRenameEdit is null)
            _desktopLayer?.SetInputActivation(false);
    }
}
