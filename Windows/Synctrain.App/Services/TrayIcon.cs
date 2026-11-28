// Copyright (C) 2026 Gordon
// SPDX-License-Identifier: MPL-2.0
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace Synctrain_App.Services;

internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 51;
    private const nuint SubclassId = 51;
    private const uint IconId = 1;
    private const uint NotifyAdd = 0;
    private const uint NotifyModify = 1;
    private const uint NotifyDelete = 2;
    private const uint NotifySetFocus = 3;
    private const uint NotifySetVersion = 4;
    private const uint IconFlag = 2;
    private const uint RegistrationFlags = 1 | IconFlag | 4 | 0x80; // Message, icon, tooltip, and ShowTip
    private const int SmallIconWidthMetric = 49;
    private const int MaxPublishRetries = 8;
    private const uint ContextMenu = 0x007b;
    private const uint Select = 0x0400;
    private const uint KeySelect = 0x0401;

    private readonly nint window;
    private readonly SubclassProc procedure;
    private readonly Action<uint> command;
    private readonly uint taskbarCreated;
    private readonly TrayAppearance appearance;
    private readonly DispatcherQueueTimer publishRetry;
    private TrayMenu? menu;
    private nint icon;
    private bool whiteIcon;
    private int iconSize;
    private bool registered;
    private bool iconNeedsPublish;
    private int publishRetries = MaxPublishRetries;
    private bool disposed;

    public bool Synchronize { get; set; }

    public TrayIcon(Window owner, Action<uint> command)
    {
        this.command = command;
        window = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        procedure = WindowProcedure;
        publishRetry = owner.DispatcherQueue.CreateTimer();
        publishRetry.Interval = TimeSpan.FromMilliseconds(500);
        publishRetry.IsRepeating = false;
        publishRetry.Tick += (_, _) =>
        {
            publishRetry.Stop();
            UpdateAppearance();
        };
        appearance = new TrayAppearance(owner);
        try
        {
            if (!SetWindowSubclass(window, procedure, SubclassId, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            appearance.Changed += UpdateAppearance;
            UpdateAppearance();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private NotifyIconData Data() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        ID = IconId,
        Tip = "Synctrain",
        Info = "",
        InfoTitle = ""
    };

    private bool PublishIcon()
    {
        iconNeedsPublish |= ReloadIcon();
        if (registered && !iconNeedsPublish) return true;

        var data = Data();
        data.Icon = icon;
        if (registered)
        {
            data.Flags = IconFlag;
            if (!ShellNotifyIcon(NotifyModify, ref data)) return false;
        }
        else
        {
            data.Flags = RegistrationFlags;
            data.Callback = CallbackMessage;
            if (!ShellNotifyIcon(NotifyAdd, ref data)) return false;

            data.Version = 4;
            if (!ShellNotifyIcon(NotifySetVersion, ref data))
            {
                // An icon using the legacy callback layout would ignore our version 4 handler.
                ShellNotifyIcon(NotifyDelete, ref data);
                return false;
            }
            registered = true;
        }

        iconNeedsPublish = false;
        return true;
    }

    private bool ReloadIcon()
    {
        var white = appearance.UseWhiteIcon();
        var dpi = GetDpiForWindow(FindWindow("Shell_TrayWnd", null));
        var size = GetSystemMetricsForDpi(SmallIconWidthMetric, dpi == 0 ? GetDpiForSystem() : dpi);
        if (icon != 0 && white == whiteIcon && size == iconSize) return false;

        var asset = white ? "TrayWhite.ico" : "TrayBlack.ico";
        var replacement = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", asset), 1, size, size, 0x10);
        if (replacement == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (icon != 0) DestroyIcon(icon);
        icon = replacement;
        whiteIcon = white;
        iconSize = size;
        return true;
    }

    private void UpdateAppearance()
    {
        if (disposed) return;
        try
        {
            menu?.SetTheme(appearance.MenuTheme);
            if (PublishIcon())
            {
                publishRetry.Stop();
                publishRetries = MaxPublishRetries;
                return;
            }
        }
        catch (Win32Exception error)
        {
            Debug.WriteLine(error);
        }

        // Explorer can be unavailable at login or still be starting when it broadcasts TaskbarCreated.
        if (publishRetries > 0 && !publishRetry.IsRunning)
        {
            publishRetries--;
            publishRetry.Start();
        }
    }

    private nint WindowProcedure(nint handle, uint message, nuint wParam, nint lParam, nuint subclass, nuint reference)
    {
        if (disposed) return DefSubclassProc(handle, message, wParam, lParam);
        try
        {
            if (taskbarCreated != 0 && message == taskbarCreated)
            {
                registered = false;
                publishRetries = MaxPublishRetries;
                menu?.Dismiss();
                UpdateAppearance();
                return 0;
            }

            if (message == CallbackMessage)
            {
                var packed = (uint)lParam;
                if (packed >> 16 != IconId) return 0;
                switch (packed & 0xffff)
                {
                    case Select:
                    case KeySelect:
                        menu?.Dismiss();
                        command(1);
                        break;
                    case ContextMenu:
                        ShowMenu();
                        break;
                }
                return 0;
            }

            if (message is 0x0015 or 0x001a or 0x02e0 or 0x031a) // System colors, settings, DPI, or theme
                UpdateAppearance();
        }
        catch (Exception error)
        {
            // An exception cannot cross the native subclass callback boundary.
            Trace.TraceWarning(error.ToString());
        }
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        var identifier = new NotifyIconIdentifier
        {
            Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            Window = window,
            ID = IconId
        };
        RectInt32 bounds;
        if (GetIconRect(ref identifier, out var rect) == 0)
            bounds = rect;
        else if (GetCursorPos(out var cursor))
            bounds = new RectInt32(cursor.X, cursor.Y, 1, 1);
        else
            return;

        menu ??= new TrayMenu(command, RestoreTrayFocus);
        menu.Show(bounds, appearance.MenuTheme, Synchronize);
    }

    private void RestoreTrayFocus()
    {
        if (!registered) return;
        var data = Data();
        ShellNotifyIcon(NotifySetFocus, ref data);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        publishRetry.Stop();
        appearance.Changed -= UpdateAppearance;
        appearance.Dispose();
        menu?.Dispose();
        if (registered)
        {
            var data = Data();
            ShellNotifyIcon(NotifyDelete, ref data);
        }
        RemoveWindowSubclass(window, procedure, SubclassId);
        if (icon != 0) DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint ID, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint ID;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public static implicit operator RectInt32(Rect rect) =>
            new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc procedure, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc procedure, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect")]
    private static extern int GetIconRect(ref NotifyIconIdentifier identifier, out Rect bounds);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointInt32 point);
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
