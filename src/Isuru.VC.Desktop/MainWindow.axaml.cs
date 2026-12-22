using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Isuru.VC.Core;

namespace Isuru.VC.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = vm;

        // Optional diagnostic CLI arguments (--tab=N --subtab=M --width=W --height=H --theme=Light|Dark)
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg[6..], out var ti))
                vm.SelectedTabIndex = Math.Clamp(ti, 0, 5);
            else if (arg.StartsWith("--subtab=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg[9..], out var sti))
                vm.ToolsSubTabIndex = Math.Clamp(sti, 0, 4);
            else if (arg.StartsWith("--width=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg[8..], out var w) && w >= 860)
                Width = w;
            else if (arg.StartsWith("--height=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg[9..], out var h) && h >= 640)
                Height = h;
            else if (arg.Equals("--theme=Light", StringComparison.OrdinalIgnoreCase))
                vm.SetThemeState("Light");
            else if (arg.Equals("--theme=Dark", StringComparison.OrdinalIgnoreCase))
                vm.SetThemeState("Dark");
        }

        // Apply saved theme immediately on startup.
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = vm.CurrentTheme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        }

        Opened += async (_, _) => await vm.RefreshTools();
        Closing += (_, e) =>
        {
            if (vm.HasWork)
            {
                e.Cancel = true;
                vm.Status = "Stop or wait for active conversions, downloads, subtitle jobs, or dependency updates before closing.";
            }
            else
            {
                vm.SaveSettings();
                vm.Dispose();
            }
        };

        KeyDown += Window_KeyDown;

        var list = this.FindControl<ListBox>("QueueList")!;
        list.AddHandler(DragDrop.DragOverEvent, DragOver);
        list.AddHandler(DragDrop.DropEvent, Drop);
    }

    private async void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O && vm.ConversionIdle)
        {
            e.Handled = true;
            vm.AddFiles(await Files("Select source media", true));
        }
        else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.T)
        {
            e.Handled = true;
            ToggleTheme();
        }
    }

    private void ManualPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddManualPath();
        }
    }

    private void QueueList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && vm.HasSelectedFile)
        {
            e.Handled = true;
            vm.RemoveCommand.Execute(null);
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        e.DragEffects = vm.ConversionIdle && e.Data.Contains(DataFormats.Files)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
#pragma warning restore CS0618
        e.Handled = true;
    }

    private void Drop(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        if (vm.ConversionIdle && e.Data.GetFiles() is { } files)
            vm.AddFiles(files.Select(f => f.TryGetLocalPath()).OfType<string>());
#pragma warning restore CS0618
        e.Handled = true;
    }

    private async Task<string[]> Files(string title, bool multi = false, FilePickerFileType[]? types = null)
    {
        var f = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = multi,
            FileTypeFilter = types
        });
        return f.Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
    }

    private async Task<string?> Folder(string title)
    {
        var f = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return f.FirstOrDefault()?.TryGetLocalPath();
    }

    private void AddManualPath()
    {
        var box = this.FindControl<TextBox>("ManualPath")!;
        var path = box.Text?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            vm.Status = "Enter an existing local media file path.";
            return;
        }
        vm.AddFiles([path]);
        box.Text = "";
    }

    private void AddPath_Click(object? s, RoutedEventArgs e) => AddManualPath();

    private void Website_Click(object? s, RoutedEventArgs e)
    {
        try { Tools.OpenExternal(AppConstants.WebsiteUrl); }
        catch (Exception ex) { vm.Status = ex.Message; }
    }

    private void OpenReadme_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "README.md"),
                Path.Combine(Environment.CurrentDirectory, "README.md")
            };
            var found = candidates.FirstOrDefault(File.Exists);
            if (found == null)
            {
                vm.Status = "README.md was not found next to the application.";
                return;
            }
            Tools.OpenExternal(found);
        }
        catch (Exception ex) { vm.Status = ex.Message; }
    }

    private async void CopyLog_Click(object? s, RoutedEventArgs e)
    {
        if (Clipboard != null && !string.IsNullOrEmpty(vm.Log))
        {
            await Clipboard.SetTextAsync(vm.Log);
            vm.Status = "Activity log copied to clipboard.";
        }
    }

    private async void AddFiles_Click(object? s, RoutedEventArgs e)
    {
        var mediaTypes = new[]
        {
            new FilePickerFileType("Media files")
            {
                Patterns = ["*.mp4", "*.mkv", "*.avi", "*.mov", "*.m4v", "*.flv", "*.webm", "*.wmv", "*.3gp", "*.ts", "*.m2ts", "*.vob", "*.ogv", "*.mp3", "*.m4a", "*.aac", "*.wav", "*.flac"]
            },
            FilePickerFileTypes.All
        };
        vm.AddFiles(await Files("Select source media", true, mediaTypes));
    }

    private async void Subtitle_Click(object? s, RoutedEventArgs e)
    {
        var f = await Files("Choose subtitles", false, [new FilePickerFileType("SRT subtitles") { Patterns = ["*.srt"] }]);
        if (f.Length > 0) vm.Subtitle = f[0];
    }

    private async void Cookies_Click(object? s, RoutedEventArgs e)
    {
        var f = await Files("Choose your own Netscape cookies file", false, [new FilePickerFileType("Text files") { Patterns = ["*.txt"] }]);
        if (f.Length > 0) vm.Cookies = f[0];
    }

    private async void OutputFolder_Click(object? s, RoutedEventArgs e)
    {
        if (await Folder("Conversion destination") is { } f) vm.OutputFolder = f;
    }

    private async void DownloadFolder_Click(object? s, RoutedEventArgs e)
    {
        if (await Folder("Download destination") is { } f) vm.DownloadFolder = f;
    }

    private async void PasteUrl_Click(object? s, RoutedEventArgs e)
    {
        if (Clipboard != null && await Clipboard.TryGetTextAsync() is { } t) vm.Url = t.Trim();
    }

    private void ToggleTheme()
    {
        var app = Application.Current!;
        var nextIsLight = app.ActualThemeVariant == ThemeVariant.Dark;
        app.RequestedThemeVariant = nextIsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        vm.SetThemeState(nextIsLight ? "Light" : "Dark");
    }

    private void Theme_Click(object? s, RoutedEventArgs e) => ToggleTheme();
}
