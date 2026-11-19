using System.Runtime.InteropServices;

namespace GlassWeather.Widget;

internal sealed class ShellTray : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Notification
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid ItemGuid;
        public nint BalloonIcon;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint action, ref Notification icon);
    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32")] private static extern nint LoadIcon(nint instance, nint name);

    private Notification notification;
    private readonly nint ownedIcon;

    public ShellTray(nint window, uint callback)
    {
        if (Environment.ProcessPath is { } exe) ExtractIconEx(exe, 0, 0, out ownedIcon, 1);
        notification = new()
        {
            Size = (uint)Marshal.SizeOf<Notification>(), Window = window, Id = 1, Flags = 1 | 2 | 4,
            Callback = callback, Icon = ownedIcon != 0 ? ownedIcon : LoadIcon(0, 32512),
            Tip = "Glass Weather", Info = "", Title = ""
        };
        Add();
    }

    public void Add() => Shell_NotifyIcon(0, ref notification);

    // NIM_MODIFY with NIF_INFO: a one-off balloon / toast from the tray icon
    public void Balloon(string title, string text)
    {
        var info = notification;
        info.Flags = 0x10;                // NIF_INFO
        info.Title = title;
        info.Info = text;
        info.InfoFlags = 1;               // NIIF_INFO
        Shell_NotifyIcon(1, ref info);
    }
    public void Dispose()
    {
        Shell_NotifyIcon(2, ref notification);
        if (ownedIcon != 0) DestroyIcon(ownedIcon);
    }
}
