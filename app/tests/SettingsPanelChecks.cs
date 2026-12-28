// SPDX-License-Identifier: MIT
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Winawdl.Xiatiao;

internal static partial class FileInteractionChecks
{
    private static void CheckSettingsPanel(string root)
    {
        var language = L.Language;
        var dark = DesktopTheme.Dark;
        using var model = new AppController(preview: true);
        model.Preview(false);
        var window = new XiatiaoWindow(model);
        var output = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
        var layoutFailures = new List<string>();
        void CheckLayout(bool success, string message, string details)
        {
            if (success) Require(true, message);
            else layoutFailures.Add($"{message} ({details})");
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        static double Center(FrameworkElement view, FrameworkElement relative) =>
            view.TranslatePoint(new Point(0, view.ActualHeight / 2), relative).Y;
        try
        {
            Require(window.Title == "Airdrop for Windows" && !L.Catalog.Values.Any(value => value.Contains("Xiatiao")),
                "The application name is identical in both languages");
            var about = window.CreateAboutWindow();
            try
            {
                var scroller = ((Grid)about.Content).Children.OfType<ScrollViewer>().Single();
                var labels = ((StackPanel)scroller.Content).Children.OfType<TextBlock>().ToArray();
                foreach (var night in new[] { false, true, false })
                {
                    DesktopTheme.Apply(night);
                    AppChecks.Save(about, 470, 620, Path.Combine(output, night ? "about-dark.png" : "about-light.png"));
                    Require(labels.Length >= 5 && labels.All(t => t.Foreground == (Brush)window.FindResource(
                        t.FontSize <= 13 ? "MutedBrush" : "InkBrush") && t.Foreground.ToString() != about.Background.ToString()),
                        "Open About text follows the active theme " + night);
                }
            }
            finally { about.Close(); DesktopTheme.Apply(dark); }
            AppChecks.Save(window, 860, 720, Path.Combine(output, "before.png"));
            var initialWindows = Application.Current.Windows.Count;
            Click(window.SettingsButton);
            var panel = window.Settings ?? throw new InvalidOperationException("Settings button did not open its panel");
            AppChecks.Save(window, 860, 720, Path.Combine(output, "opened.png"));
            window.ShowSettings();
            Require(window.Settings == panel && Application.Current.Windows.Count == initialWindows &&
                    Window.GetWindow(panel) == window && !window.RootLayout.IsEnabled && window.SettingsHost.IsEnabled &&
                    !window.FileList.IsEnabled && !window.SendButton.IsEnabled && !window.AirDropSwitch.IsEnabled,
                "Settings owns input in the main window without creating another window");
            Require(panel.VersionLabel.Text.StartsWith("Airdrop for Windows  ", StringComparison.Ordinal) &&
                    panel.LanguageChoice.SelectedValue as string == model.Language,
                "Settings shows the product name and current preference" +
                (Equals(panel.LanguageChoice.SelectedValue, model.Language) ? "" : $" ({panel.LanguageChoice.SelectedValue} vs {model.Language})"));
            foreach (var (lang, scale, width, height, night) in new[]
            {
                ("zh-CN", 1d, 860, 720, false), ("en", 1.25, 640, 480, false),
                ("en", 1.5, 720, 600, true), ("zh-CN", 2d, 860, 720, true)
            })
            {
                DesktopTheme.Apply(night);
                model.Language = lang;
                var key = $"{lang}-{(int)(scale * 100)}";
                AppChecks.Save(window, width, height, Path.Combine(output, key + ".png"), scale);
                try { AppChecks.CheckTitleBar(window, width); }
                catch (InvalidOperationException ex) { layoutFailures.Add($"{key} {ex.Message}"); }
                var choice = panel.LanguageChoice;
                var label = (TextBlock)choice.Template.FindName("SelectedLanguage", choice);
                var glyph = (FrameworkElement)choice.Template.FindName("Chevron", choice);
                var center = choice.ActualHeight / 2;
                var tolerance = 1.05 / scale;
                bool aligned = label.Text == (lang == "en" ? "English" : "简体中文") &&
                        Math.Abs(Center(label, choice) - center) <= tolerance &&
                        Math.Abs(Center(panel.LanguageLabel, choice) - center) <= tolerance &&
                        Math.Abs(Center(glyph, choice) - center) <= tolerance;
                CheckLayout(aligned, "Language text, label and chevron share one center line at " + key,
                    $"{label.Text} {Center(label, choice)}, {Center(panel.LanguageLabel, choice)}, {Center(glyph, choice)} vs {center}");
                var version = panel.VersionLabel;
                double versionSpace = version.ActualWidth + version.Margin.Left + version.Margin.Right;
                double footerGap = version.TranslatePoint(new Point(version.ActualWidth, 0), panel.UpdatesButton).X;
                CheckLayout(Math.Abs(Center(panel.DeviceLabel, panel.DeviceField) - panel.DeviceField.ActualHeight / 2) <= tolerance &&
                        Math.Abs(Center(panel.Sheet, window.ShellFrame) - height / 2d) <= tolerance &&
                        Math.Abs(panel.Sheet.ActualWidth - 500) <= 1 && Math.Abs(panel.Sheet.ActualHeight - 388) <= 1 &&
                        version.ActualWidth > 0 && versionSpace >= version.DesiredSize.Width - tolerance && footerGap < 0 &&
                        panel.UpdatesButton.ActualWidth > 40 && panel.NoticesButton.ActualWidth > 32,
                        "Settings rows, footer and centered panel fit " + key,
                        $"{panel.Sheet.RenderSize}, center {Center(panel.Sheet, window.ShellFrame)}, name {Center(panel.DeviceLabel, panel.DeviceField)} of {panel.DeviceField.ActualHeight}, footer {versionSpace}/{version.DesiredSize.Width}, gap {footerGap}");
                var options = new[] { panel.SystemTheme, panel.LightTheme, panel.DarkTheme };
                var titles = lang == "en" ? new[] { "System", "Light", "Dark" } : new[] { "跟随系统", "浅色", "深色" };
                CheckLayout(options.Select(r => r.Content).SequenceEqual(titles) && panel.SystemTheme.IsChecked == true &&
                        options.All(r => r.ActualWidth >= 74 && Math.Abs(Center(r, panel.ThemeSelector) - panel.ThemeSelector.ActualHeight / 2) <= tolerance) &&
                        Math.Abs(Center(panel.ThemeLabel, panel.ThemeSelector) - panel.ThemeSelector.ActualHeight / 2) <= tolerance &&
                        Math.Abs(panel.ThemeSelector.TranslatePoint(new Point(), panel.DeviceField).X) <= tolerance,
                        "Theme choices are localized and aligned at " + key, string.Join(", ", options.Select(r => $"{r.Content} {r.RenderSize}")));
                var frame = panel.PanelFrame;
                CheckLayout(frame.BorderThickness.Top > 0 && !Equals(frame.BorderBrush.ToString(), frame.Background.ToString()) &&
                        !Equals(frame.Background.ToString(), window.RootLayout.Background.ToString()) &&
                        window.WindowEdge.BorderThickness.Top > 0 && window.WindowEdge.BorderBrush is SolidColorBrush &&
                        !Equals(window.WindowEdge.BorderBrush.ToString(), window.RootLayout.Background.ToString()),
                    "Main window and modal have distinct edges in " + key, $"{frame.BorderBrush} {frame.Background} {window.WindowEdge.BorderBrush}");
            }

            var count = model.Sender.Files.Count;
            var file = Path.Combine(output, "before.png");
            window.BeginSend();
            Require(!window.ShowSendFiles([file]) && !window.IsSendPanelOpen && model.Sender.Files.Count == count,
                "Settings blocks tray and Explorer send entry without replacing the queue");
            AppChecks.Save(window, 860, 720, Path.Combine(output, "busy.png"));
            Require(panel.SettingsError.Text == L.T("请先关闭设置，再发起投送。"), "The sender sees why the picker is blocked");
            model.ReportFileError("Settings error");
            AppChecks.Save(window, 860, 720, Path.Combine(output, "error.png"));
            Require(panel.SettingsError.Text == model.ErrorText && model.HasError, "A blocked send never replaces subsequent errors");
            model.ClearTransientFileError();
            Click(panel.CloseButton);
            Require(!window.IsSettingsOpen && window.RootLayout.IsEnabled && window.SettingsHost.Content is null &&
                    window.SettingsHost.Visibility == Visibility.Collapsed, "Closing settings returns control and removes its content");
            window.ApplyLayout(640);
            Click(window.MiniSettings);
            Require(window.Settings is not null && !window.RootLayout.IsEnabled, "Compact settings uses the same modal host");
            var originalName = model.DeviceName;
            window.Settings!.DeviceField.Text = "Uncommitted";
            window.DismissSettings(discardEdit: true);
            Require(model.DeviceName == originalName, "Discard leaves the published name unchanged");
            window.BeginSend();
            window.ShowSettings();
            Require(window.IsSendPanelOpen && !window.IsSettingsOpen, "Send and settings cannot overlap");
            window.CloseSendPanel();
            window.ShowSettings();
            AppChecks.Save(window, 860, 720, Path.Combine(output, "before-hide.png"));
            bool cancelOnce = true;
            window.Closing += (_, e) =>
            {
                if (!cancelOnce) return;
                cancelOnce = false;
                e.Cancel = true;
                window.Hide();
            };
            window.Close();
            Require(!window.IsSettingsOpen && window.SettingsHost.Content == null && window.RootLayout.IsEnabled &&
                Application.Current.Windows.Count == initialWindows, "Close to tray leaves no detached settings panel or disabled owner");
            if (layoutFailures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, layoutFailures));
        }
        finally
        {
            window.Close();
            L.SetLanguage(language);
            DesktopTheme.Apply(dark);
        }
        CheckThemeChoices(output);
    }

    private static void CheckThemeChoices(string output)
    {
        var previousLanguage = L.Language;
        var previousMode = DesktopTheme.Mode;
        var previousDark = DesktopTheme.Dark;
        var data = Directory.CreateDirectory(Path.Combine(output, "profile")).FullName;
        var path = Path.Combine(data, "settings.json");
        var radio = new NoRadio();
        var original = new { Name = "Test PC", Folder = data, Enabled = false, AskBeforeReceiving = true, Language = "zh-CN" };
        try
        {
            Store.Write(path, original);
            var initial = File.ReadAllText(path);
            using (var model = new AppController(false, data, radio))
            {
                var window = new XiatiaoWindow(model);
                try
                {
                    window.ShowSettings();
                    var panel = window.Settings!;
                    void Capture(string name) => AppChecks.Save(window, 720, 480, Path.Combine(output, name + ".png"));
                    Capture("system");
                    var systemDark = DesktopTheme.Dark;
                    Require(panel.SystemTheme.IsChecked == true && model.Theme == AppTheme.System && File.ReadAllText(path) == initial,
                        "Opening an old profile follows Windows without rewriting it");
                    DesktopTheme.SystemThemeChanged(true);
                    Capture("system-dark");
                    var dark = (window.RootLayout.Background.ToString(), panel.PanelFrame.Background.ToString());
                    DesktopTheme.SystemThemeChanged(false);
                    Capture("system-light");
                    var light = (window.RootLayout.Background.ToString(), panel.PanelFrame.Background.ToString());
                    Require(dark.Item1 != light.Item1 && dark.Item2 != light.Item2 && File.ReadAllText(path) == initial,
                        "System changes recolor both surfaces without changing the preference");

                    foreach (var (choice, mode, expected) in new[] {
                        (panel.DarkTheme, AppTheme.Dark, dark), (panel.LightTheme, AppTheme.Light, light) })
                    {
                        choice.IsChecked = true;
                        DesktopTheme.SystemThemeChanged(mode != AppTheme.Dark);
                        Capture("fixed-" + mode);
                        var saved = Store.LoadPreferences(data, out var damaged);
                        Require(choice.IsChecked == true && new[] { panel.SystemTheme, panel.LightTheme, panel.DarkTheme }.Count(b => b.IsChecked == true) == 1 &&
                                model.Theme == mode && DesktopTheme.Mode == mode && !damaged && saved.Theme == mode &&
                                saved.AskBeforeReceiving && !saved.Enabled && saved.Name == original.Name && saved.Folder == data &&
                                (window.RootLayout.Background.ToString(), panel.PanelFrame.Background.ToString()) == expected,
                            $"Manual {mode} persists and ignores a conflicting Windows theme change");
                    }
                    window.DismissSettings();
                    window.ShowSettings();
                    panel = window.Settings!;
                    Capture("reopened");
                    Require(panel.LightTheme.IsChecked == true, "Reopening Settings keeps the selected theme");
                    var hold = Directory.CreateDirectory(path + ".tmp");
                    try
                    {
                        panel.DarkTheme.IsChecked = true;
                        Capture("failed-write");
                        Require(panel.LightTheme.IsChecked == true && panel.DarkTheme.IsChecked != true && !DesktopTheme.Dark &&
                                model.Theme == AppTheme.Light && Store.LoadPreferences(data, out _).Theme == AppTheme.Light &&
                                panel.SettingsError.Text == L.T("主题未能保存，已保留原来的选择。"),
                            "A failed theme save restores the control, palette and persisted value");
                    }
                    finally { hold.Delete(); }
                    model.ClearTransientFileError();
                    panel.SystemTheme.IsChecked = true;
                    Require(DesktopTheme.Mode == AppTheme.System && DesktopTheme.Dark == systemDark &&
                        Store.LoadPreferences(data, out _).Theme == AppTheme.System,
                        "Returning to System immediately reads the current Windows preference");
                    panel.DarkTheme.IsChecked = true;
                }
                finally { window.Close(); }
            }
            DesktopTheme.Select(AppTheme.Light);
            using (var restarted = new AppController(false, data, radio))
            {
                Require(restarted.Theme == AppTheme.Dark && DesktopTheme.Mode == AppTheme.Dark && DesktopTheme.Dark && radio.Starts == 0,
                    "The saved theme is restored before the first window without starting a receiver");
            }
            foreach (var unsupported in new object?[] { "unknown", null, 4, new { flags = 1 } })
            {
                Store.Write(path, new { original.Name, original.Folder, Enabled = true, AskBeforeReceiving = false, Theme = unsupported });
                var saved = Store.LoadPreferences(data, out var damaged);
                Require(!damaged && saved.Theme == AppTheme.System && saved.Enabled && !saved.AskBeforeReceiving,
                    "Unknown theme values keep the receive policy and fall back to System");
            }
        }
        finally
        {
            DesktopTheme.Select(previousMode);
            DesktopTheme.Apply(previousDark);
            L.SetLanguage(previousLanguage);
        }
    }
}
