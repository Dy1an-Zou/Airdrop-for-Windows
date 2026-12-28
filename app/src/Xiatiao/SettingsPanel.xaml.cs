// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Winawdl.Xiatiao;

public partial class SettingsPanel : UserControl
{
    private readonly AppController _model;
    private readonly Action _about;
    private readonly Action _dismiss;
    private bool _finished;
    internal SettingsPanel(AppController model, Action about, Action dismiss)
    {
        (_model, _about, _dismiss) = (model, about, dismiss);
        InitializeComponent();
        DataContext = model;
        // A previous acknowledgement must not overwrite a newer keyboard edit.
        DeviceField.Text = model.EditingName;
        ShowThemeChoice();
        var logo = Path.Combine(AppContext.BaseDirectory, "assets", "xiatiao-airdrop.png");
        if (File.Exists(logo)) Logo.Source = new BitmapImage(new Uri(logo));
        VersionLabel.Text = $"{L.ProductName}  {typeof(SettingsPanel).Assembly.GetName().Version!.ToString(3)}";
        Loaded += (_, _) => FocusSettings();
    }
    private void ShowThemeChoice()
    {
        var choice = _model.Theme switch
        {
            AppTheme.Light => LightTheme,
            AppTheme.Dark => DarkTheme,
            _ => SystemTheme
        };
        choice.IsChecked = true;
    }
    private void ThemeChecked(object sender, RoutedEventArgs e)
    {
        if (!_finished && sender is RadioButton { Tag: AppTheme mode } && !_model.TrySetTheme(mode))
            ShowThemeChoice();
    }
    internal void FocusSettings()
    {
        if (!_finished && IsVisible && !IsKeyboardFocusWithin && Window.GetWindow(this)?.IsActive == true)
            DeviceField.Focus();
    }
    internal void Finish(bool discardEdit)
    {
        if (_finished) return;
        _finished = true;
        LanguageChoice.IsDropDownOpen = false;
        if (!discardEdit) SaveName();
    }
    private void AboutClicked(object sender, RoutedEventArgs e) => _about();
    private void CloseClicked(object sender, RoutedEventArgs e) => _dismiss();
    private void NameLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_finished) SaveName();
    }
    private void NameKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SaveName();
    }
    internal async void SaveName()
    {
        var next = DeviceField.Text.Trim();
        if (next == _model.EditingName) return;
        await _model.ApplySettingAsync("name", next);
        if (!_finished && next == DeviceField.Text.Trim())
            DeviceField.Text = _model.EditingName;
    }
    private void CheckUpdates(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { _model.ReportFileError("浏览器未能打开，请稍后重试"); }
    }
}
