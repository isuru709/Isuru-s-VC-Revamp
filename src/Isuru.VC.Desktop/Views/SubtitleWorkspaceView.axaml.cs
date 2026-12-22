using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Isuru.VC.Desktop.ViewModels;

namespace Isuru.VC.Desktop.Views;

public partial class SubtitleWorkspaceView : UserControl
{
    public SubtitleWorkspaceView()
    {
        InitializeComponent();
        var list = this.FindControl<ListBox>("MediaQueueList");
        if (list != null)
        {
            list.AddHandler(DragDrop.DragOverEvent, OnDragOver);
            list.AddHandler(DragDrop.DropEvent, OnDrop);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
#pragma warning restore CS0618
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        if (DataContext is SubtitleWorkspaceViewModel vm && e.Data.GetFiles() is { } files)
            vm.AddVideos(files.Select(f => f.TryGetLocalPath()).OfType<string>());
#pragma warning restore CS0618
        e.Handled = true;
    }

    private async void AddVideos_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SubtitleWorkspaceViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select video files for subtitles or merge",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Video files") { Patterns = ["*.mp4", "*.mkv", "*.avi", "*.mov", "*.m4v", "*.webm", "*.flv", "*.ts"] },
                FilePickerFileTypes.All
            ]
        });
        vm.AddVideos(files.Select(x => x.TryGetLocalPath()).OfType<string>());
    }

    private async void BrowseMergeSub_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SubtitleWorkspaceViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose subtitle file to merge",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Subtitle files") { Patterns = ["*.srt", "*.ass", "*.ssa", "*.vtt"] }, FilePickerFileTypes.All]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p)
        {
            vm.MergeSubtitlePath = p;
            vm.SyncSubtitlePath = p;
            vm.PreviewText = Isuru.VC.Core.Subtitles.SubtitleDownloadService.ReadPreviewText(p);
        }
    }

    private async void BrowseSyncSub_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SubtitleWorkspaceViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose subtitle file to synchronize",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Subtitle files") { Patterns = ["*.srt", "*.ass", "*.ssa", "*.vtt"] }, FilePickerFileTypes.All]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p)
        {
            vm.SyncSubtitlePath = p;
            vm.SyncPreviewText = Isuru.VC.Core.Subtitles.SubtitleDownloadService.ReadPreviewText(p, 25);
        }
    }

    private async void BrowseMergeOut_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SubtitleWorkspaceViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose merge output folder", AllowMultiple = false });
        if (dirs.FirstOrDefault()?.TryGetLocalPath() is { } d) vm.MergeOutputFolder = d;
    }

    private async void CopySubInfo_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SubtitleWorkspaceViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(vm.FormatSelectedSubtitleInfo());
    }
}
