using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Isuru.VC.Desktop.ViewModels;

namespace Isuru.VC.Desktop.Views;

public partial class PlayerView : UserControl
{
    public PlayerView() => InitializeComponent();

    private async void BrowseMedia_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Select media file", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) vm.PlayerInput = p;
    }

    private async void PasteMedia_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null && await top.Clipboard.TryGetTextAsync() is { } t)
            vm.PlayerInput = t.Trim();
    }

    private async void LoadExternalSubtitle_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose subtitle file to load into active mpv",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Subtitle files") { Patterns = ["*.srt", "*.ass", "*.ssa", "*.vtt"] }, FilePickerFileTypes.All]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p)
            await vm.LoadExternalSubtitleAsync(p);
    }

    private async void ScreenshotFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose screenshot directory", AllowMultiple = false });
        if (dirs.FirstOrDefault()?.TryGetLocalPath() is { } d) vm.ScreenshotDirectory = d;
    }
}
