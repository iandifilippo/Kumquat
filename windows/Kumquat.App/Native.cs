using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

namespace KumquatApp;

/// <summary>The few Windows calls WPF doesn't cover.</summary>
static partial class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint Type; public MOUSEINPUT Mouse; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int Dx, Dy; public uint Data, Flags, Time; public nint Extra; }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorPos(out POINT p);
    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static partial nint SetWindowLongPtr(nint window, int index, nint value);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromPoint(POINT p, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetMonitorInfo(nint monitor, ref MONITORINFO info);
    [LibraryImport("shcore.dll")] private static partial int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [LibraryImport("user32.dll")] private static partial uint SendInput(uint count, [In] INPUT[] inputs, int size);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("user32.dll")] public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint FindWindowEx(nint parent, nint after, string type, string? title);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT { public nint Window; public uint Function; public string From; public string? To; public ushort Flags; public int Aborted; public nint Names; public string? Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref SHFILEOPSTRUCT operation);

    /// <summary>
    /// Moves a file or folder to the Recycle Bin. Where there is none (USB sticks, network folders) Windows asks
    /// before deleting it for good. False if it is still there.
    /// </summary>
    public static bool Recycle(string path)
    {
        // Delete; allow undo, don't ask about normal deletes, no progress window, but do warn when it would be permanent.
        var operation = new SHFILEOPSTRUCT { Function = 3, From = Path.GetFullPath(path) + "\0\0", Flags = 0x40 | 0x10 | 0x4 | 0x4000 };
        return SHFileOperationW(ref operation) == 0 && operation.Aborted == 0 && !Path.Exists(path);
    }

    static bool Down(int key) => GetAsyncKeyState(key) < 0;

    /// <summary>The button people drag with, also when left and right are swapped.</summary>
    public static bool DragButtonDown => Down(GetSystemMetrics(23) != 0 ? 0x02 : 0x01);
    public static bool KeyDown(string trigger) => Down(trigger switch { "Ctrl" => 0x11, "Alt" => 0x12, _ => 0x10 });

    /// <summary>Never takes the focus and stays out of Alt+Tab.</summary>
    public static void MakeOverlay(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        SetWindowLongPtr(handle, -20, GetWindowLongPtr(handle, -20) | 0x08000000 | 0x80);
    }

    /// <summary>Work area and scale of the monitor under a point, in physical pixels.</summary>
    public static (RECT Work, double Scale) Monitor(POINT p)
    {
        var monitor = MonitorFromPoint(p, 2);
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        return (info.Work, GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1);
    }

    public static void Place(Window window, double x, double y, double w, double h)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        // Twice: crossing to a monitor with another scale makes Windows resize the window in between.
        for (var i = 0; i < 2; i++) SetWindowPos(handle, -1, (int)x, (int)y, (int)Math.Ceiling(w), (int)Math.Ceiling(h), 0x10);
    }

    /// <summary>Moves the mouse one pixel and back, so the app being dragged from notices the window that just appeared.</summary>
    public static void NudgeMouse()
    {
        INPUT Move(int dx) => new() { Mouse = new() { Dx = dx, Flags = 1 } };
        SendInput(2, [Move(1), Move(-1)], Marshal.SizeOf<INPUT>());
    }

    public static bool SystemIsDark =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider { [PreserveSig] int QueryService(in Guid service, in Guid type, [MarshalAs(UnmanagedType.IUnknown)] out object? result); }
    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleWindow { void GetWindow(out nint window); void ContextSensitiveHelp(bool enter); }

    /// <summary>The files selected in the File Explorer window (and tab) in front.</summary>
    public static List<string> ExplorerSelection()
    {
        var files = new List<string>();
        try
        {
            var front = GetForegroundWindow();
            // The tab in use is the first of the window's tabs.
            var tab = FindWindowEx(front, 0, "ShellTabWindowClass", null);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            foreach (dynamic window in shell.Windows())
            {
                if ((nint)(long)window.HWND != front) continue;
                if (tab != 0 && window is IServiceProvider provider)
                {
                    provider.QueryService(new("4C96BE40-915C-11CF-99D3-00AA004AE837"), new("00000114-0000-0000-C000-000000000046"), out var browser);
                    if (browser is IOleWindow ole) { ole.GetWindow(out var handle); if (handle != tab) continue; }
                }
                foreach (dynamic item in window.Document.SelectedItems()) if (Path.Exists((string)item.Path)) files.Add((string)item.Path);
                break;
            }
        }
        catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
        return files;
    }
}

/// <summary>Everything Kumquat writes to the registry. All of it is under the current user and is undone by the same switch.</summary>
static class Integration
{
    static string Exe => Environment.ProcessPath!;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string[] MenuKeys = [@"Software\Classes\*\shell\Kumquat", @"Software\Classes\Directory\shell\Kumquat"];
    const string FolderTypeKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell";

    public static bool OpenAtLogin
    {
        get => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("Kumquat") != null;
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Kumquat", $"\"{Exe}\" --background"); else key.DeleteValue("Kumquat", false);
        }
    }

    public static bool ContextMenu
    {
        get => Registry.CurrentUser.OpenSubKey(MenuKeys[0]) != null;
        set
        {
            foreach (var path in MenuKeys)
            {
                Registry.CurrentUser.DeleteSubKeyTree(path, false);
                if (!value) continue;
                using var key = Registry.CurrentUser.CreateSubKey(path);
                key.SetValue("", L("Convert with Kumquat"));
                key.SetValue("Icon", Exe);
                key.SetValue("MultiSelectModel", "Player");
                using var command = key.CreateSubKey("command");
                command.SetValue("", $"\"{Exe}\" --open \"%1\"");
            }
        }
    }

    /// <summary>
    /// File Explorer reads into every folder to guess whether it holds music, pictures or documents, which is what
    /// makes big folders slow to open. This is Windows' own setting for treating them all as general folders.
    /// </summary>
    public static bool FastFolders
    {
        get => Registry.CurrentUser.OpenSubKey(FolderTypeKey)?.GetValue("FolderType") as string == "NotSpecified";
        set
        {
            if (value == FastFolders) return;
            Settings.Current.MadeFoldersFast = value;
            Settings.Current.Save();
            using var key = Registry.CurrentUser.CreateSubKey(FolderTypeKey);
            if (value) key.SetValue("FolderType", "NotSpecified"); else key.DeleteValue("FolderType", false);
        }
    }
}
