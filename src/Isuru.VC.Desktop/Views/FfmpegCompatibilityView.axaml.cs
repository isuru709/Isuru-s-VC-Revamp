using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Isuru.VC.Desktop.ViewModels;

namespace Isuru.VC.Desktop.Views;

public partial class FfmpegCompatibilityView : UserControl
{
    public FfmpegCompatibilityView() => InitializeComponent();

    private async void SelectCustomFfmpeg_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FfmpegCompatibilityViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select folder containing paired FFmpeg & FFprobe executables",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            await vm.SelectCustomFolderAsync(path);
    }

    private async void CopyReport_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FfmpegCompatibilityViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
        {
            await top.Clipboard.SetTextAsync(vm.BuildCompatibilityReportText());
            vm.StatusMessage = "FFmpeg compatibility report copied to clipboard.";
        }
    }
}
