using System.Runtime.InteropServices;
using TuckPane.Core;

namespace TuckPane.Services;

internal static class StartupJobDetachment
{
    private const int JobObjectBasicLimitInformationClass = 2;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int SwShownormal = 1;
    private const int CsidlDesktop = 0;
    private const int SwcDesktop = 0x08;
    private const int SwfoNeedDispatch = 0x01;
    private const uint SvgioBackground = 0;

    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IidShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");

    internal static bool TryRelaunchOutsideKillOnCloseJob(string[] args, string instanceMutexName)
    {
        try
        {
            if (!TryQueryCurrentJobLimitFlags(out bool inJob, out uint limitFlags)) return false;
            string? testRoot = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT");
            bool primaryRunning = IsPrimaryInstanceRunning(instanceMutexName);
            if (!StartupJobPolicy.ShouldAttemptDetach(args, testRoot, primaryRunning, inJob, limitFlags))
                return false;

            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath)) return false;

            string argumentLine = StartupJobPolicy.BuildDetachedArgumentString(args);
            string workingDirectory = Path.GetDirectoryName(processPath) ?? Environment.CurrentDirectory;

            if (TryLaunchViaExplorer(processPath, argumentLine, workingDirectory))
            {
                AppLogger.Lifecycle("job-detach-relaunch", $"method=explorer limitFlags=0x{limitFlags:X}");
                return true;
            }

            if (StartupJobPolicy.CanBreakawayFromJob(limitFlags) &&
                TryLaunchWithBreakaway(processPath, argumentLine, workingDirectory))
            {
                AppLogger.Lifecycle("job-detach-relaunch", $"method=breakaway limitFlags=0x{limitFlags:X}");
                return true;
            }

            AppLogger.Lifecycle("job-detach-fallback", $"limitFlags=0x{limitFlags:X}");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("启动 Job Object 脱离检查失败，将继续正常启动。", ex);
            return false;
        }
    }

    internal static bool TryQueryCurrentJobLimitFlags(out bool inJob, out uint limitFlags)
    {
        inJob = false;
        limitFlags = 0;
        IntPtr process = GetCurrentProcess();
        if (!IsProcessInJob(process, IntPtr.Zero, out inJob)) return false;
        if (!inJob) return true;

        int size = Marshal.SizeOf<JOBOBJECT_BASIC_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(IntPtr.Zero, JobObjectBasicLimitInformationClass, buffer, (uint)size, out _))
                return false;
            JOBOBJECT_BASIC_LIMIT_INFORMATION info = Marshal.PtrToStructure<JOBOBJECT_BASIC_LIMIT_INFORMATION>(buffer);
            limitFlags = info.LimitFlags;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsPrimaryInstanceRunning(string instanceMutexName)
    {
        if (Mutex.TryOpenExisting($"Local\\{instanceMutexName}", out Mutex? existing))
        {
            existing.Dispose();
            return true;
        }
        return false;
    }

    private static bool TryLaunchViaExplorer(string executablePath, string arguments, string workingDirectory)
    {
        object? shellWindowsObj = null;
        object? desktopDispatch = null;
        object? browserObj = null;
        IShellView? shellView = null;
        object? backgroundObj = null;
        object? appObj = null;
        try
        {
            Type? shellWindowsType = Type.GetTypeFromCLSID(ClsidShellWindows);
            if (shellWindowsType is null) return false;
            shellWindowsObj = Activator.CreateInstance(shellWindowsType);
            if (shellWindowsObj is not IShellWindows shellWindows) return false;

            object location = CsidlDesktop;
            object root = Type.Missing;
            desktopDispatch = shellWindows.FindWindowSW(ref location, ref root, SwcDesktop, out _, SwfoNeedDispatch);
            if (desktopDispatch is not IServiceProvider serviceProvider) return false;

            Guid service = SidTopLevelBrowser;
            Guid browserIid = IidShellBrowser;
            if (serviceProvider.QueryService(ref service, ref browserIid, out IntPtr browserPtr) < 0 ||
                browserPtr == IntPtr.Zero) return false;
            try
            {
                browserObj = Marshal.GetObjectForIUnknown(browserPtr);
            }
            finally
            {
                Marshal.Release(browserPtr);
            }
            if (browserObj is not IShellBrowser shellBrowser) return false;

            if (shellBrowser.QueryActiveShellView(out shellView) < 0 || shellView is null) return false;

            Guid dispatchIid = IidDispatch;
            if (shellView.GetItemObject(SvgioBackground, ref dispatchIid, out backgroundObj) < 0 ||
                backgroundObj is not IShellFolderViewDual folderView) return false;

            appObj = folderView.Application;
            if (appObj is not IShellDispatch2 shellDispatch) return false;

            shellDispatch.ShellExecute(executablePath, arguments, workingDirectory, "open", SwShownormal);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObject(appObj);
            ReleaseComObject(backgroundObj);
            ReleaseComObject(shellView);
            ReleaseComObject(browserObj);
            ReleaseComObject(desktopDispatch);
            ReleaseComObject(shellWindowsObj);
        }
    }

    private static bool TryLaunchWithBreakaway(string executablePath, string arguments, string workingDirectory)
    {
        var startupInfo = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        string commandLine = $"{StartupJobPolicy.QuoteWindowsArgument(executablePath)} {arguments}";
        if (!CreateProcessW(
                executablePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                inheritHandles: false,
                CreateBreakawayFromJob | CreateUnicodeEnvironment,
                IntPtr.Zero,
                workingDirectory,
                ref startupInfo,
                out PROCESS_INFORMATION processInfo))
        {
            return false;
        }
        if (processInfo.hThread != IntPtr.Zero) _ = CloseHandle(processInfo.hThread);
        if (processInfo.hProcess != IntPtr.Zero) _ = CloseHandle(processInfo.hProcess);
        return true;
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) _ = Marshal.ReleaseComObject(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        IntPtr jobHandle,
        int infoClass,
        IntPtr jobObjectInfo,
        uint jobObjectInfoLength,
        out uint returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? applicationName,
        string commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [ComImport]
    [Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellWindows
    {
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW(
            [In, Out, MarshalAs(UnmanagedType.Struct)] ref object location,
            [In, Out, MarshalAs(UnmanagedType.Struct)] ref object root,
            int windowClass,
            out int window,
            int options);
    }

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid interfaceId, out IntPtr result);
    }

    [ComImport]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        [PreserveSig] int InsertMenusSB(IntPtr menu, IntPtr widths);
        [PreserveSig] int SetMenuSB(IntPtr menu, IntPtr oleMenu, IntPtr activeObject);
        [PreserveSig] int RemoveMenusSB(IntPtr menu);
        [PreserveSig] int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool enable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr message, ushort id);
        [PreserveSig] int BrowseObject(IntPtr itemIdList, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr window);
        [PreserveSig] int SendControlMsg(uint id, uint message, UIntPtr wParam, IntPtr lParam, out IntPtr result);
        [PreserveSig] int QueryActiveShellView(out IShellView shellView);
    }

    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        [PreserveSig] int TranslateAccelerator(IntPtr msg);
        [PreserveSig] int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool enable);
        [PreserveSig] int UIActivate(uint state);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(IntPtr prevView, IntPtr folderSettings, IntPtr shellBrowser, IntPtr viewRect, out IntPtr window);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(IntPtr folderSettings);
        [PreserveSig] int AddPropertySheetPages(uint reserved, IntPtr callback, IntPtr lParam);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidlItem, uint flags);
        [PreserveSig] int GetItemObject(uint item, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out object? result);
    }

    [ComImport]
    [Guid("E7A1AF80-4D96-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellFolderViewDual
    {
        object Application { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
    }

    [ComImport]
    [Guid("A4C6892C-3BA9-11D2-9DEA-00C04FB16162")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellDispatch2
    {
        void ShellExecute(
            [MarshalAs(UnmanagedType.BStr)] string file,
            [In, MarshalAs(UnmanagedType.Struct)] object arguments,
            [In, MarshalAs(UnmanagedType.Struct)] object directory,
            [In, MarshalAs(UnmanagedType.Struct)] object operation,
            [In, MarshalAs(UnmanagedType.Struct)] object show);
    }
}
