// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace Winawdl.Xiatiao;

public partial class XiatiaoWindow
{
    private bool _fileOperationBusy => _model.FileOperationBusy;
    private string _fileSummaryTemplate = "";
    private object[] _fileSummaryArguments = Array.Empty<object>();

    private void SetFileSummary(string template, params object[] arguments)
    {
        _fileSummaryTemplate = template;
        _fileSummaryArguments = arguments;
        RefreshFileSummary();
    }

    private void RefreshFileSummary()
    {
        if (FileSelectionSummary is not null)
            FileSelectionSummary.Text = L.F(_fileSummaryTemplate, _fileSummaryArguments);
    }

    private ReceivedItem[] SelectedFiles()
    {
        var selected = FileList.SelectedItems.Cast<ReceivedItem>();
        return FileList.SelectedItems.Count < 16
            ? selected.Where(_model.Files.Contains).ToArray()
            : selected.Where(_model.Files.ToHashSet().Contains).ToArray();
    }

    private void FileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FileSelectionSummary is null || _fileOperationBusy) return;
        _model.ClearTransientFileError();
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is ReceivedItem file) file.RefreshAvailability();
        else if (e.AddedItems.Count > 1) FileMarqueeSelection.FindChild<ShelfPanel>(FileList)?.RefreshVisible();
        ShowSelectionSummary();
    }

    private void ShowSelectionSummary()
    {
        var count = FileList.SelectedItems.Count;
        if (count > 0 && FileList.SelectedItems.Cast<ReceivedItem>().Any(f => f.IsLivePhoto))
            SetFileSummary("已选 {0} 项。实况照片拖出时带照片和 MOV，按住 Alt 只带照片", count);
        else if (count > 0) SetFileSummary("已选 {0} 项，可以直接拖走", count);
        else if (FileList.Items.Count > 0) SetFileSummary("{0} 项，可以直接拖到别的窗口", FileList.Items.Count);
        else SetFileSummary("文件会存到“{0}”", _model.FolderName);
    }

    private void FileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (_fileOperationBusy || FileList.SelectedItems.Count == 0 || (e.CursorLeft >= 0 &&
            (e.OriginalSource is not DependencyObject origin || ItemsControl.ContainerFromElement(FileList, origin) is not ListBoxItem)))
            e.Handled = true;
    }

    private void FileRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(FileList, source) is not ListBoxItem item) return;
        // Preserve a multi-selection when its member is right-clicked.
        if (!item.IsSelected) { FileList.SelectedItems.Clear(); item.IsSelected = true; }
        item.Focus();
    }

    private void FileMenuOpened(object sender, RoutedEventArgs e)
    {
        var selected = SelectedFiles();
        var available = selected.Length > 0 && selected.All(file => File.Exists(file.FullPath));
        OpenFileMenu.IsEnabled = RevealFileMenu.IsEnabled = !_fileOperationBusy && available && selected.Length == 1;
        CopyFilesMenu.IsEnabled = CopyToMenu.IsEnabled = RecycleFilesMenu.IsEnabled = !_fileOperationBusy && available && selected.All(f => f.Exists);
        SendFilesMenu.IsEnabled = _model.IsEnabled && CopyFilesMenu.IsEnabled;
        CopyStillsMenu.Visibility = selected.Length > 0 && selected.All(f => f.IsLivePhoto) ? Visibility.Visible : Visibility.Collapsed;
        CopyStillsMenu.IsEnabled = !_fileOperationBusy && available;
        ConfirmFilesMenu.IsEnabled = !_fileOperationBusy && selected.Any(file => File.Exists(file.FullPath));
        CopyPathsMenu.IsEnabled = RemoveHistoryMenu.IsEnabled = !_fileOperationBusy && selected.Length > 0;
    }

    private void FileDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin && LivePhotoPreview.IsPlayButton(origin)) return;
        if (_fileOperationBusy || e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(FileList, source) is not ListBoxItem { DataContext: ReceivedItem file }) return;
        _model.OpenFileCommand.Execute(file);
        e.Handled = true;
    }

    private void FileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin && LivePhotoPreview.IsPlayButton(origin)) return;
        if (e.Key == Key.Escape && FileMarqueeSelection.Cancel(FileList)) { e.Handled = true; return; }
        if (_fileOperationBusy) return;
        var control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (control && e.Key == Key.A) { FileList.SelectAll(); e.Handled = true; }
        else if (control && e.Key == Key.C)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) CopyPathsClicked(sender, e);
            else CopySelectedClicked(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift) RecycleSelectedClicked(sender, e);
            else if (Keyboard.Modifiers == ModifierKeys.None) RemoveSelectedClicked(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { OpenSelectedClicked(sender, e); e.Handled = true; }
        else if (e.Key == Key.Escape) { FileList.UnselectAll(); e.Handled = true; }
    }

    private void OpenSelectedClicked(object sender, RoutedEventArgs e)
    { var selected = SelectedFiles(); if (!_fileOperationBusy && selected.Length == 1) _model.OpenFileCommand.Execute(selected[0]); }

    private void RevealSelectedClicked(object sender, RoutedEventArgs e)
    { var selected = SelectedFiles(); if (!_fileOperationBusy && selected.Length == 1) _model.ShowFileCommand.Execute(selected[0]); }

    internal static (ReceivedItem[] Original, ReceivedItem[] Current) ReviewFiles(ReceivedItem[] selected)
    {
        var pairs = new List<(ReceivedItem Original, ReceivedItem Current)>();
        foreach (var file in selected)
        {
            try
            {
                var copy = FileIdentity.Capture(file.FullPath, file.ReceivedAt);
                (copy.SenderName, copy.BatchId) = (file.SenderName, file.BatchId);
                if (file.LiveVideo is { } video)
                {
                    var movie = FileIdentity.Capture(video.FullPath, video.ReceivedAt);
                    (movie.SenderName, movie.BatchId) = (video.SenderName, video.BatchId);
                    if (file.Identity == copy.Identity && video.Identity == movie.Identity)
                        copy.LiveGroup = movie.LiveGroup = file.LiveGroup;
                    if (LivePhotos.Group([copy, movie]).Count != 1) continue;
                }
                pairs.Add((file, copy));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return (pairs.Select(p => p.Original).ToArray(), pairs.Select(p => p.Current).ToArray());
    }

    private void ConfirmFilesClicked(object sender, RoutedEventArgs e) => FileAction(() =>
    {
        var selected = SelectedFiles();
        if (selected.Length == 0) return;
        var (original, current) = ReviewFiles(selected);
        if (current.Length == 0) throw new IOException("所选文件均无法核实，接收记录未更改。");
        var text = L.F("将这 {0} 条记录关联到原路径上现有的文件？请先核实文件内容。此操作不移动或删除磁盘文件。", current.Length);
        if (current.Any(x => x.IsLivePhoto)) text += Environment.NewLine + L.T("实况照片会同时核实照片和 MOV。");
        if (current.Length != selected.Length)
            text += Environment.NewLine + L.F("另有 {0} 条记录无法核实，将保持原样。", selected.Length - current.Length);
        if (MessageBox.Show(this, text, L.T("重新确认文件"), MessageBoxButton.OKCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            _model.ConfirmFiles(original, current);
    });

    private void CopySelectedClicked(object sender, RoutedEventArgs e) => CopyOriginals(false);
    private void CopyStillsClicked(object sender, RoutedEventArgs e) => CopyOriginals(true);
    private void CopyOriginals(bool stillOnly) => FileAction(() =>
    {
        var selected = LivePhotos.Expand(SelectedFiles(), stillOnly).ToArray();
        if (selected.Length == 0) return;
        var paths = new StringCollection();
        paths.AddRange(selected.Select(FileIdentity.VerifiedPath).ToArray());
        Clipboard.SetFileDropList(paths);
        SetFileSummary("已复制 {0} 个文件，可粘贴到文件夹", selected.Length);
    });

    private void CopyPathsClicked(object sender, RoutedEventArgs e) => FileAction(() =>
    {
        var selected = LivePhotos.Expand(SelectedFiles()).ToArray();
        if (selected.Length == 0) return;
        Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(file => file.FullPath)));
        SetFileSummary("已复制 {0} 个文件路径", selected.Length);
    });

    private async void CopyToClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOperationBusy) return;
        var selected = SelectedFiles();
        if (selected.Length == 0) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = L.T("将所选文件复制到"), Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        await CopyToFolderAsync(selected, picker.FolderName);
    }

    internal async Task CopyToFolderAsync(ReceivedItem[] selected, string destination)
    {
        if (_fileOperationBusy || selected.Length == 0) return;
        if (!_model.BeginFileOperation()) return;
        var copied = 0;
        try
        {
            FileList.IsEnabled = false;
            SetFileSummary("正在复制 {0} 个文件…", LivePhotos.Expand(selected).Count());
            await Task.Run(() =>
            {
                foreach (var file in selected)
                {
                    if (file.IsLivePhoto) ReceivedFileActions.CopyLivePhoto(file, destination, () => copied++);
                    else { ReceivedFileActions.CopyTo(file, destination); copied++; }
                }
            });
            _model.ClearTransientFileError();
            SetFileSummary("已复制 {0} 个文件；同名文件自动保留两份", copied);
        }
        catch (Exception error) when (FileError(error))
        {
            ShowSelectionSummary();
            foreach (var file in selected) file.RefreshAvailability();
            if (copied == 0) _model.ReportFileError(error);
            else _model.ReportFileError("已复制 {0} 个文件。其余文件复制失败：{1}", copied, error);
        }
        finally { EndFileOperation(); }
    }

    private void RemoveSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOperationBusy) return;
        var selected = SelectedFiles();
        if (selected.Length == 0) return;
        if (_model.RemoveHistory(selected))
            SetFileSummary("已移除 {0} 条记录，磁盘文件仍保留", selected.Length);
        else ShowSelectionSummary();
    }

    private async void RecycleSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOperationBusy) return;
        var rows = SelectedFiles();
        var selected = LivePhotos.Expand(rows).ToArray();
        if (selected.Length == 0) return;
        var question = L.F("将选中的 {0} 个文件移到回收站？\n对应记录也会移除。", selected.Length);
        if (rows.Any(f => f.IsLivePhoto)) question += Environment.NewLine + L.T("实况照片的照片和 MOV 都会移到回收站。");
        if (MessageBox.Show(this, question, L.T("移到回收站"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var owner = new WindowInteropHelper(this).Handle;
        await RecycleRowsAsync(rows, row => RecycleFiles.Move(row, owner));
    }

    internal async Task RecycleRowsAsync(ReceivedItem[] rows, Action<ReceivedItem> move)
    {
        if (!_model.BeginFileOperation()) return;
        try
        {
            FileList.IsEnabled = false;
            SetFileSummary("正在移到回收站…");
            var recycled = new List<ReceivedItem>();
            var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    foreach (var row in rows)
                    {
                        if (row.LiveVideo is { } movie) FileIdentity.VerifiedPath(movie);
                        move(row); recycled.Add(row);
                        if (row.LiveVideo is { } clip) { move(clip); recycled.Add(clip); }
                    }
                    completion.SetResult(null);
                }
                catch (Exception error) { completion.SetResult(error); }
            }) { IsBackground = true, Name = "AirDrop recycle files" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            var error = await completion.Task;
            if (recycled.Count == 0) ShowSelectionSummary();
            else SetFileSummary("已将 {0} 个文件移到回收站", recycled.Count);
            var historySaved = _model.RemoveRecycled(recycled);
            if (!historySaved)
                foreach (var file in rows) file.RefreshAvailability();
            if (error is not null)
            {
                if (recycled.Count == 0) _model.ReportFileError(error);
                else if (historySaved) _model.ReportFileError("已处理 {0} 个文件，其余文件保留：{1}", recycled.Count, error);
                else _model.ReportFileError(error);
            }
        }
        finally { EndFileOperation(); }
    }

    private void ClearHistoryClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOperationBusy || _model.Files.Count == 0) return;
        if (MessageBox.Show(this, L.T("清空所有接收记录？\n已保存的文件不会删除。"), L.T("清空记录"), MessageBoxButton.OKCancel,
                MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            _model.ClearHistoryCommand.Execute(null);
    }

    private void EndFileOperation()
    {
        _model.EndFileOperation();
        FileList.IsEnabled = true;
    }

    private void FileAction(Action action)
    {
        if (_fileOperationBusy) return;
        _model.FileAction(action);
    }

    private static bool FileError(Exception error) => error is IOException or UnauthorizedAccessException or
        COMException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private void SendFilesClicked(object sender, RoutedEventArgs e) => FileAction(() =>
    {
        if (!_model.IsEnabled) return;
        var paths = LivePhotos.Expand(SelectedFiles()).Select(FileIdentity.VerifiedPath).ToArray();
        if (paths.Length > 0) ShowSendFiles(paths);
    });
}
