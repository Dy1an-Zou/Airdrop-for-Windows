// SPDX-License-Identifier: MIT
using System.Windows;
using System.Windows.Input;

namespace Winawdl.Xiatiao;

// The standalone preview and the main window render exactly the same sender.
public partial class SendWindow : Window
{
    internal SendWindow(SenderController sender)
    {
        InitializeComponent();
        DataContext = sender;
        FileDropInput.Attach(this, sender);
        Surface.Initialize(sender);
        Surface.Open();
        Surface.Dismissed += (_, _) => Close();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) e.Handled = Surface.Dismiss(); };
        Closed += (_, _) => Surface.Detach();
    }
}
