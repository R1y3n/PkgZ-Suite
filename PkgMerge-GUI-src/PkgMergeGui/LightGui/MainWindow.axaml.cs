#nullable enable
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using PkgMergeGui.ViewModel;

namespace PkgMergeGui.LightGui;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
#if DEBUG
        this.AttachDevTools();
#endif
        // Drag a file or folder from the desktop straight onto a box.
        foreach (var name in new[] { "BaseBox", "UpdateBox", "OutputBox" })
        {
            if (this.FindControl<TextBox>(name) is { } box)
            {
                box.AddHandler(DragDrop.DragOverEvent, OnDragOver, RoutingStrategies.Bubble, true);
                box.AddHandler(DragDrop.DropEvent, OnDrop, RoutingStrategies.Bubble, true);
            }
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var path = e.Data.GetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        switch ((sender as Control)?.Name)
        {
            case "BaseBox": vm.BasePath = path; break;
            case "UpdateBox": vm.UpdatePath = path; break;
            case "OutputBox": vm.OutputDir = Directory.Exists(path) ? path : (Path.GetDirectoryName(path) ?? path); break;
        }
        e.Handled = true;
    }

    // Keyboard shortcuts (also shown in tooltips):
    //   Ctrl+O      choose the game file
    //   Ctrl+Enter  start the merge (only when everything is valid)
    //   Ctrl+L      show / hide technical details
    //   F11         full screen on / off
    //   Esc         close settings or the "stop?" question (never stops a merge on its own)
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not MainViewModel vm) return;

        if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control) { vm.BrowseBaseCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control)
        {
            if (vm.StartMergeCommand.CanExecute(null)) vm.StartMergeCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Control) { vm.ToggleLogCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.F11) { WindowState = WindowState == WindowState.FullScreen ? WindowState.Maximized : WindowState.FullScreen; e.Handled = true; }
        else if (e.Key == Key.Escape && vm.ConfirmingStop) { vm.DismissStopQuestion(); e.Handled = true; }
        else if (e.Key == Key.Escape && vm.SettingsExpanded) { vm.SettingsExpanded = false; e.Handled = true; }
    }
}
