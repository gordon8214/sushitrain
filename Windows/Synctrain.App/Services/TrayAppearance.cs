// Copyright (C) 2026 Gordon
// SPDX-License-Identifier: MPL-2.0
using Microsoft.UI.Dispatching;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;

namespace Synctrain_App.Services;

internal sealed class TrayAppearance : IDisposable
{
    // Windows can give its taskbar and apps different color modes.
    private const string ThemesKey = @"Software\Microsoft\Windows\CurrentVersion\Themes";
    private const string PersonalizeKey = ThemesKey + @"\Personalize";
    private const uint RegistryWatchFilter = 0x10000000 | 0x1 | 0x4; // Thread agnostic, subkey names, and values
    private readonly DispatcherQueue dispatcher;
    private readonly ThemeSettings contrast;
    private readonly RegistryKey? themes;
    private readonly AutoResetEvent? registryChanged;
    private readonly RegisteredWaitHandle? registryWait;
    private bool disposed;

    public event Action? Changed;

    public TrayAppearance(Window owner)
    {
        dispatcher = owner.DispatcherQueue;
        contrast = ThemeSettings.CreateForWindowId(owner.AppWindow.Id);
        contrast.Changed += ContrastChanged;

        try
        {
            // Watch the parent so removing or recreating Personalize also refreshes the tray.
            themes = Registry.CurrentUser.OpenSubKey(ThemesKey, RegistryRights.Notify);
            if (themes is null) return;
            registryChanged = new AutoResetEvent(false);
            if (WatchRegistry())
                registryWait = ThreadPool.RegisterWaitForSingleObject(
                    registryChanged, (_, _) => dispatcher.TryEnqueue(RegistryChanged), null, Timeout.Infinite, false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
        {
            Debug.WriteLine(error);
        }
    }

    public ElementTheme MenuTheme => contrast.HighContrast
        ? ElementTheme.Default
        : UsesLightTaskbar() ? ElementTheme.Light : ElementTheme.Dark;

    public bool UseWhiteIcon()
    {
        if (!contrast.HighContrast) return !UsesLightTaskbar();
        var background = GetSysColor(5); // COLOR_WINDOW
        var luminance = 0.2126 * LinearChannel(background)
            + 0.7152 * LinearChannel(background >> 8)
            + 0.0722 * LinearChannel(background >> 16);
        var contrastAgainstWhite = 1.05 / (luminance + 0.05);
        var contrastAgainstBlack = (luminance + 0.05) / 0.05;
        return contrastAgainstWhite > contrastAgainstBlack;
    }

    private static double LinearChannel(uint color)
    {
        var channel = (color & 0xff) / 255.0;
        return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
    }

    private static bool UsesLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("SystemUsesLightTheme") is 1;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
        {
            Debug.WriteLine(error);
            return false;
        }
    }

    private bool WatchRegistry()
    {
        var result = RegNotifyChangeKeyValue(
            themes!.Handle, true, RegistryWatchFilter, registryChanged!.SafeWaitHandle, true);
        if (result == 0) return true;

        // The window still receives system settings broadcasts if the registry watch is unavailable.
        Debug.WriteLine(new Win32Exception(result));
        return false;
    }

    private void RegistryChanged()
    {
        if (disposed) return;
        WatchRegistry();
        Changed?.Invoke();
    }

    private void ContrastChanged(ThemeSettings sender, object args) =>
        dispatcher.TryEnqueue(() =>
        {
            if (!disposed) Changed?.Invoke();
        });

    public void Dispose()
    {
        disposed = true;
        contrast.Changed -= ContrastChanged;
        registryWait?.Unregister(null);
        themes?.Dispose();
        registryChanged?.Dispose();
    }

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(
        SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter,
        SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);
}
