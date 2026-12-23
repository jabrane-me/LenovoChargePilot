using System.Windows;
using Microsoft.Win32;

namespace ChargePilot.App;

public static class ThemeManager
{
    private static readonly object Gate = new();
    private static bool trackingSystemEvents;
    private static ThemeMode configuredMode = ThemeMode.System;

    public static bool IsDark { get; private set; }

    public static ThemeMode ConfiguredMode => configuredMode;

    public static event EventHandler<bool>? ThemeChanged;

    public static void StartSystemTracking()
    {
        lock (Gate)
        {
            if (trackingSystemEvents)
            {
                return;
            }

            SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            trackingSystemEvents = true;
        }
    }

    public static void StopSystemTracking()
    {
        lock (Gate)
        {
            if (!trackingSystemEvents)
            {
                return;
            }

            SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            trackingSystemEvents = false;
        }
    }

    public static void Apply(ThemeMode mode, bool forceNotify = false)
    {
        configuredMode = mode;
        ThemeMode resolved = Resolve(mode);
        bool nextIsDark = resolved == ThemeMode.Dark;
        bool changed = IsDark != nextIsDark || forceNotify;
        IsDark = nextIsDark;

        System.Windows.Application? application = System.Windows.Application.Current;
        if (application is not null)
        {
            ResourceDictionary resources = application.Resources;
            ResourceDictionary? existing = resources.MergedDictionaries.FirstOrDefault(dictionary =>
                dictionary.Source?.OriginalString.Contains("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase) == true
                || dictionary.Source?.OriginalString.Contains("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase) == true);

            string targetSource = nextIsDark
                ? "/ChargePilot.App;component/Themes/Dark.xaml"
                : "/ChargePilot.App;component/Themes/Light.xaml";

            if (existing is null
                || !string.Equals(existing.Source?.OriginalString, targetSource, StringComparison.OrdinalIgnoreCase))
            {
                if (existing is not null)
                {
                    resources.MergedDictionaries.Remove(existing);
                }

                resources.MergedDictionaries.Insert(0, new ResourceDictionary { Source = new Uri(targetSource, UriKind.Relative) });
                changed = true;
            }

            foreach (Window window in application.Windows)
            {
                DwmWindowChromeHelper.SyncTheme(window, nextIsDark);
            }
        }

        if (changed)
        {
            ThemeChanged?.Invoke(null, nextIsDark);
        }
    }

    public static bool IsSystemTaskbarLight()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("SystemUsesLightTheme") ?? key?.GetValue("AppsUseLightTheme");
            return value is int light && light != 0;
        }
        catch
        {
            return false;
        }
    }

    public static ThemeMode Resolve(ThemeMode mode)
    {
        if (mode != ThemeMode.System)
        {
            return mode;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("AppsUseLightTheme");
            return value is int light && light == 0 ? ThemeMode.Dark : ThemeMode.Light;
        }
        catch
        {
            return ThemeMode.Light;
        }
    }

    private static void SystemEvents_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        System.Windows.Application? application = System.Windows.Application.Current;
        if (application is null)
        {
            return;
        }

        _ = application.Dispatcher.BeginInvoke(() =>
        {
            if (configuredMode == ThemeMode.System)
            {
                Apply(ThemeMode.System, forceNotify: true);
            }
            else
            {
                // Taskbar polarity may have changed even if app theme is pinned.
                ThemeChanged?.Invoke(null, IsDark);
            }
        });
    }
}
