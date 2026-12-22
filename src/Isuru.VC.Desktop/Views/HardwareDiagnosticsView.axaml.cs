using Avalonia.Controls;
using Avalonia.Interactivity;
using Isuru.VC.Desktop.ViewModels;

namespace Isuru.VC.Desktop.Views;

public partial class HardwareDiagnosticsView : UserControl
{
    public HardwareDiagnosticsView() => InitializeComponent();

    private async void CopyReport_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HardwareDiagnosticsViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(vm.BuildDiagnosticReportText());
    }

    private async void CopyCommand_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HardwareDiagnosticsViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(vm.SelectedFfmpegCommand);
    }

    private async void CopySelectedDiag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HardwareDiagnosticsViewModel vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(vm.SelectedDiagnosticReport);
    }
}
