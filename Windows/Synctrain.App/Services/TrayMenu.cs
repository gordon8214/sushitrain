// Copyright (C) 2026 Gordon
// SPDX-License-Identifier: MPL-2.0
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.System;

namespace Synctrain_App.Services;

internal sealed class TrayMenu : IDisposable
{
    private const int AnchorSize = 2;
    private readonly Window window = new() { Title = "Synctrain tray menu" };
    private readonly Grid root = new();
    private readonly Border anchor = new()
    {
        Width = 1,
        Height = 1,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly MenuFlyout flyout = new() { ShouldConstrainToRootBounds = false };
    private readonly nint handle;
    private readonly Action<uint> command;
    private readonly Action restoreTrayFocus;
    private bool showing;
    private bool closing;
    private bool disposed;
    private (RectInt32 Icon, bool Synchronize)? pendingShow;
    private bool restoreFocusOnClose;

    public TrayMenu(Action<uint> command, Action restoreTrayFocus)
    {
        this.command = command;
        this.restoreTrayFocus = restoreTrayFocus;
        try
        {
            var appWindow = window.AppWindow;
            appWindow.IsShownInSwitchers = false;
            var presenter = (OverlappedPresenter)appWindow.Presenter;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = true;
            root.Children.Add(anchor);
            window.Content = root;

            // WinUI draws the unconstrained flyout in its own popup window. The
            // tiny XAML host only supplies the anchor and keyboard focus.
            handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            const int extendedStyle = -20;
            const int layered = 0x80000;
            SetWindowLongPtr(handle, extendedStyle, GetWindowLongPtr(handle, extendedStyle) | layered);
            if (!SetLayeredWindowAttributes(handle, 0, 0, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            anchor.Loaded += (_, _) => OpenFlyout();
            flyout.Closing += (_, _) => closing = true;
            flyout.Closed += (_, _) => FlyoutClosed();
            appWindow.Closing += (_, args) =>
            {
                if (disposed) return;
                args.Cancel = true;
                Dismiss();
            };
            window.Activated += (_, args) =>
            {
                if (showing && args.WindowActivationState == WindowActivationState.Deactivated && !restoreFocusOnClose)
                    Dismiss();
            };
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    public void Show(RectInt32 icon, ElementTheme theme, bool synchronize)
    {
        if (disposed) return;
        SetTheme(theme);
        if (closing)
        {
            pendingShow = (icon, synchronize);
            return;
        }
        if (showing) return;

        try
        {
            ShowMenu(icon, synchronize);
        }
        catch (Exception error)
        {
            Dismiss();
            Trace.TraceWarning(error.ToString());
        }
    }

    private void ShowMenu(RectInt32 icon, bool synchronize)
    {
        flyout.Items.Clear();
        AddItem("Open Synctrain", 1);
        AddItem("Settings", 6);
        if (synchronize)
        {
            AddItem("Pause All Devices", 2);
            AddItem("Resume All Devices", 3);
            AddItem("Rescan All Folders", 4);
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        AddItem("Quit Synctrain", 5);

        var center = new PointInt32(icon.X + icon.Width / 2, icon.Y + icon.Height / 2);
        var display = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        work.X += display.OuterBounds.X;
        work.Y += display.OuterBounds.Y;
        var below = center.Y < work.Y + work.Height / 2;
        var x = Math.Clamp(icon.X + icon.Width - AnchorSize, work.X, work.X + work.Width - AnchorSize);
        var y = Math.Clamp(below ? icon.Y + icon.Height : icon.Y - AnchorSize, work.Y, work.Y + work.Height - AnchorSize);
        flyout.Placement = below ? FlyoutPlacementMode.BottomEdgeAlignedRight : FlyoutPlacementMode.TopEdgeAlignedRight;

        window.AppWindow.MoveAndResize(new RectInt32(x, y, AnchorSize, AnchorSize));
        showing = true;
        window.Activate();
        SetForegroundWindow(handle);
        OpenFlyout();
    }

    public void SetTheme(ElementTheme theme) => root.RequestedTheme = theme;

    private void OpenFlyout()
    {
        if (!showing || closing || !anchor.IsLoaded || flyout.IsOpen) return;
        try
        {
            flyout.ShowAt(anchor);
        }
        catch (Exception error)
        {
            Dismiss();
            Trace.TraceWarning(error.ToString());
        }
    }

    private void FlyoutClosed()
    {
        if (disposed) return;
        var restore = restoreFocusOnClose;
        showing = false;
        restoreFocusOnClose = false;
        window.AppWindow.Hide();

        // WinUI clears the previous flyout's state after raising Closed.
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (disposed) return;
            closing = false;
            if (pendingShow is { } request)
            {
                pendingShow = null;
                Show(request.Icon, root.RequestedTheme, request.Synchronize);
            }
            else if (restore)
            {
                restoreTrayFocus();
            }
        });
    }

    private void AddItem(string text, uint id)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key == VirtualKey.Escape) restoreFocusOnClose = true;
        }), true);
        item.Click += (_, _) =>
        {
            Dismiss();
            window.DispatcherQueue.TryEnqueue(() => command(id));
        };
        flyout.Items.Add(item);
    }

    public void Dismiss()
    {
        pendingShow = null;
        if (!showing) return;
        showing = false;
        restoreFocusOnClose = false;
        if (flyout.IsOpen)
        {
            closing = true;
            flyout.Hide();
        }
        window.AppWindow.Hide();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Dismiss();
        window.Close();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);
}
