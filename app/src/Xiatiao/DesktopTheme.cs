// SPDX-License-Identifier: MIT
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Winawdl.Xiatiao;

public enum AppTheme { System, Light, Dark }

public static class DesktopTheme
{
    public static FontFamily Font { get; } = new(new Uri(Path.Combine(AppContext.BaseDirectory,
        "assets", "fonts") + Path.DirectorySeparatorChar), "./#Inter, ./#Noto Sans SC, Segoe UI, Microsoft YaHei UI");

    internal static AppTheme Mode { get; private set; } = AppTheme.System;
    internal static bool Dark { get; private set; } = ReadSystemTheme();
    private static readonly List<WeakReference<ThemePalette>> Palettes = [];
    internal static void Attach(ThemePalette palette)
    {
        Palettes.RemoveAll(reference => !reference.TryGetTarget(out _));
        Palettes.Add(new(palette));
        palette.Load(Dark);
    }

    private static bool ReadSystemTheme()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }

    internal static void Select(AppTheme mode)
    {
        Mode = mode;
        Apply(mode == AppTheme.System ? ReadSystemTheme() : mode == AppTheme.Dark);
    }

    internal static void SystemThemeChanged(bool dark)
    {
        // A notification posted while following Windows can arrive after a manual choice.
        if (Mode == AppTheme.System) Apply(dark);
    }

    internal static void Apply(bool dark)
    {
        if (Dark == dark) return;
        Dark = dark;
        foreach (var reference in Palettes.ToArray())
            if (reference.TryGetTarget(out var palette)) palette.Load(dark);
    }

    internal static void Monitor(Application app)
    {
        void OnChange(object sender, UserPreferenceChangedEventArgs e)
        {
            if (!app.Dispatcher.HasShutdownStarted)
                app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => SystemThemeChanged(ReadSystemTheme())));
        }
        SystemEvents.UserPreferenceChanged += OnChange;
        app.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnChange;
    }
}

public sealed class ThemePalette : ResourceDictionary
{
    public ThemePalette() => DesktopTheme.Attach(this);
    internal void Load(bool dark)
    {
        var style = dark ? "Dark" : "Light";
        Source = new Uri($"/XiatiaoAirDrop;component/src/Xiatiao/Xiatiao.Colors.{style}.xaml", UriKind.Relative);
        this["CanvasBrush"] = this["WindowBgBrush"];
        this["SurfaceBrush"] = this["ControlBgBrush"];
        this["InkBrush"] = this["TextPrimaryBrush"];
        this["MutedBrush"] = this["TextSecondaryBrush"];
        this["LineBrush"] = this["SeparatorBrush"];
        this["AccentSoftBrush"] = this["InviteBgBrush"];
        this["ErrorBrush"] = this["DestructiveBrush"];
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var popup = ((SolidColorBrush)this["PopupBgBrush"]).Color;
            this["PopupBgBrush"] = new SolidColorBrush(Color.FromRgb(popup.R, popup.G, popup.B));
        }
    }
}
