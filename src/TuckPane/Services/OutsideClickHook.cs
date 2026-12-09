using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace TuckPane.Services;

internal sealed class OutsideClickHook : IDisposable
{
    private readonly IntPtr _window;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<NativeMethods.POINT> _outsideClick;
    private long _generation;
    private bool _active;

    internal OutsideClickHook(IntPtr window, DispatcherQueue dispatcher, Action<NativeMethods.POINT> outsideClick)
    {
        _window = window;
        _dispatcher = dispatcher;
        _outsideClick = outsideClick;
    }

    public void Start()
    {
        if (_active) return;
        _active = true;
        SharedMouseHookHost.Register(this);
    }

    public void Stop() => StopNow();

    public void Dispose() => StopNow();

    private void OnGlobalButtonDown(NativeMethods.POINT clickPoint)
    {
        if (!Volatile.Read(ref _active)) return;
        if (!NativeMethods.GetWindowRect(_window, out NativeMethods.RECT windowRect)) return;
        bool outside = clickPoint.X < windowRect.Left || clickPoint.X >= windowRect.Right ||
            clickPoint.Y < windowRect.Top || clickPoint.Y >= windowRect.Bottom;
        if (!outside) return;

        long generation = Volatile.Read(ref _generation);
        _ = _dispatcher.TryEnqueue(() =>
        {
            if (Volatile.Read(ref _active) && generation == Volatile.Read(ref _generation))
            {
                _outsideClick(clickPoint);
            }
        });
    }

    private void StopNow()
    {
        // Retire callbacks already queued on the UI dispatcher, even if Start follows immediately.
        Interlocked.Increment(ref _generation);
        if (!_active) return;
        _active = false;
        SharedMouseHookHost.Unregister(this);
    }

    // Runs a single shared WH_MOUSE_LL on a dedicated lightweight message-pump thread so UI-thread work
    // never stalls the global Windows mouse cursor or causes Windows to silently drop the hook.
    private static class SharedMouseHookHost
    {
        private static readonly object Gate = new();
        private static OutsideClickHook[] _listeners = [];
        private static Thread? _thread;
        private static uint _threadId;

        internal static void Register(OutsideClickHook listener)
        {
            TaskCompletionSource<bool>? waitReady = null;
            lock (Gate)
            {
                if (Array.IndexOf(_listeners, listener) >= 0) return;
                _listeners = [.. _listeners, listener];
                if (_thread is null)
                {
                    waitReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var thread = new Thread(RunHookLoop)
                    {
                        IsBackground = true,
                        Name = "TuckPane OutsideClickHook"
                    };
                    _thread = thread;
                    thread.Start((thread, waitReady));
                }
            }
            waitReady?.Task.Wait(500);
        }

        internal static void Unregister(OutsideClickHook listener)
        {
            uint threadToStop = 0;
            lock (Gate)
            {
                int index = Array.IndexOf(_listeners, listener);
                if (index < 0) return;
                if (_listeners.Length == 1)
                {
                    _listeners = [];
                    threadToStop = _threadId;
                    _thread = null;
                    _threadId = 0;
                }
                else
                {
                    var next = new OutsideClickHook[_listeners.Length - 1];
                    if (index > 0) Array.Copy(_listeners, 0, next, 0, index);
                    if (index < next.Length) Array.Copy(_listeners, index + 1, next, index, next.Length - index);
                    _listeners = next;
                }
            }
            if (threadToStop != 0)
            {
                _ = NativeMethods.PostThreadMessage(threadToStop, NativeMethods.WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            }
        }

        private static void RunHookLoop(object? state)
        {
            (Thread self, TaskCompletionSource<bool> ready) = ((Thread, TaskCompletionSource<bool>))state!;
            uint currentThreadId = NativeMethods.GetCurrentThreadId();
            IntPtr hook = IntPtr.Zero;
            NativeMethods.HookProc proc = (int code, IntPtr wParam, IntPtr lParam) =>
            {
                if (code >= 0)
                {
                    int message = wParam.ToInt32();
                    if (message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN)
                    {
                        var point = new NativeMethods.POINT
                        {
                            X = Marshal.ReadInt32(lParam, 0),
                            Y = Marshal.ReadInt32(lParam, 4)
                        };
                        OutsideClickHook[] snapshot = Volatile.Read(ref _listeners);
                        for (int i = 0; i < snapshot.Length; i++)
                        {
                            snapshot[i].OnGlobalButtonDown(point);
                        }
                    }
                }
                return NativeMethods.CallNextHookEx(hook, code, wParam, lParam);
            };

            try
            {
                // Per Win32 spec, PeekMessage(PM_NOREMOVE) synchronously creates the thread's message queue
                // so PostThreadMessage(WM_QUIT) from Unregister can never be lost.
                _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
                lock (Gate)
                {
                    if (!ReferenceEquals(_thread, self) || _listeners.Length == 0) return;
                    _threadId = currentThreadId;
                }
                hook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_MOUSE_LL,
                    proc,
                    NativeMethods.GetModuleHandle(null),
                    0);
                if (hook == IntPtr.Zero)
                {
                    AppLogger.Error("无法安装外部点击捕获钩子。");
                    return;
                }
                ready.TrySetResult(true);

                while (NativeMethods.GetMessage(out _, IntPtr.Zero, 0, 0) > 0)
                {
                    // Hook callbacks are dispatched by GetMessage on this dedicated thread.
                }
            }
            finally
            {
                ready.TrySetResult(false);
                if (hook != IntPtr.Zero)
                {
                    _ = NativeMethods.UnhookWindowsHookEx(hook);
                }
                lock (Gate)
                {
                    if (ReferenceEquals(_thread, self))
                    {
                        _thread = null;
                        _threadId = 0;
                    }
                }
                GC.KeepAlive(proc);
            }
        }
    }
}
