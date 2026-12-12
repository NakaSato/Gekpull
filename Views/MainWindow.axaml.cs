using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Gekpull.Models;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class MainWindow : Window
{
    private SendPacketWindow? _sendPacket;
    private MainViewModel? _vm;
    /// <summary>Size and place while not maximized, so a maximized window saves the size it returns to.</summary>
    private Avalonia.Size _normalSize;
    private Avalonia.PixelPoint _normalPosition;

    public MainWindow()
    {
        InitializeComponent();
        _normalSize = new Avalonia.Size(Width, Height);
        SizeChanged += (_, e) => { if (WindowState == WindowState.Normal) _normalSize = e.NewSize; };
        PositionChanged += (_, e) => { if (WindowState == WindowState.Normal) _normalPosition = e.Point; };
    }

    /// <summary>The window as saved in a workspace's layout.</summary>
    private WorkspaceWindow CaptureWindow() => new(
        Math.Round(_normalSize.Width), Math.Round(_normalSize.Height), _normalPosition.X, _normalPosition.Y,
        WindowState == WindowState.Maximized, Math.Round(Body.ColumnDefinitions[0].ActualWidth));

    /// <summary>
    /// Applies a saved window layout. The size is kept within the screen it opens on; the position is used only if
    /// the window's top-left area is on a screen now (monitors change between machines).
    /// </summary>
    private void ApplyWindow(object? sender, WorkspaceWindow w)
    {
        if (WindowState == WindowState.Maximized && !w.Maximized)
            WindowState = WindowState.Normal;
        if (w.X is int x && w.Y is int y && Screens.All.Any(sc => sc.WorkingArea.Contains(new Avalonia.PixelPoint(x + 40, y + 20))))
            Position = new Avalonia.PixelPoint(x, y);
        var area = (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea;
        double scale = (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Scaling ?? 1;
        double maxW = area is { } a ? a.Width / scale : double.MaxValue, maxH = area is { } b ? b.Height / scale : double.MaxValue;
        if (w.Width >= 400 && w.Height >= 300) // ignore a damaged or tiny size
        {
            Width = Math.Min(w.Width, maxW);
            Height = Math.Min(w.Height, maxH);
        }
        if (w.TreeWidth is double tree && tree >= 120)
            Body.ColumnDefinitions[0].Width = new GridLength(Math.Min(tree, Math.Max(120, Width - 400)));
        if (w.Maximized)
            WindowState = WindowState.Maximized;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.EditConnectionRequested -= OnEditConnection;
            _vm.SendPacketRequested -= OnSendPacket;
            _vm.OpenWorkspaceRequested -= OnOpenWorkspace;
            _vm.SaveWorkspaceAsRequested -= OnSaveWorkspaceAs;
            _vm.StartWriteLogRequested -= OnChooseWriteLog;
            _vm.WindowLayoutRequested -= ApplyWindow;
            _vm.CaptureWindow = null;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.EditConnectionRequested += OnEditConnection;
            _vm.SendPacketRequested += OnSendPacket;
            _vm.OpenWorkspaceRequested += OnOpenWorkspace;
            _vm.SaveWorkspaceAsRequested += OnSaveWorkspaceAs;
            _vm.StartWriteLogRequested += OnChooseWriteLog;
            _vm.WindowLayoutRequested += ApplyWindow;
            _vm.CaptureWindow = CaptureWindow;
        }
    }

    internal static readonly FilePickerFileType WorkspaceFiles = new("Gekpull workspace") { Patterns = ["*" + Workspace.Extension, "*.json"] };

    private async void OnOpenWorkspace(object? sender, EventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Workspace",
            FileTypeFilter = [WorkspaceFiles, FilePickerFileTypes.All],
        });
        if (files is [var file] && file.TryGetLocalPath() is { } path && _vm is not null)
            await _vm.LoadWorkspaceAsync(path);
    }

    private async void OnSaveWorkspaceAs(object? sender, EventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Workspace",
            SuggestedFileName = "workspace" + Workspace.Extension,
            DefaultExtension = "json",
            FileTypeChoices = [WorkspaceFiles],
        });
        if (file?.TryGetLocalPath() is { } path && _vm is not null)
            await _vm.SaveWorkspaceAsync(path);
    }

    /// <summary>Tools > Log Device Writes to File…: lines are appended, so an existing log is kept.</summary>
    private async void OnChooseWriteLog(object? sender, EventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Log device writes to (new lines are appended)",
            SuggestedFileName = "gekpull-writes.csv",
            DefaultExtension = "csv",
            ShowOverwritePrompt = false,
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        if (file?.TryGetLocalPath() is { } path && _vm is not null)
            _vm.StartWriteLog(path);
    }

    /// <summary>Connection settings dialog (modal).</summary>
    private async void OnEditConnection(object? sender, ConnectionViewModel conn)
    {
        conn.RefreshPortsCommand.Execute(null);
        await new ConnectionDialog { DataContext = conn }.ShowDialog(this);
    }

    /// <summary>Tools > Send Packet…: one non-modal builder window, reused while open.</summary>
    private void OnSendPacket(object? sender, ConnectionViewModel conn)
    {
        if (_sendPacket is not null)
        {
            _sendPacket.Close();
            _sendPacket = null;
        }
        var defaults = _vm?.ActivePoll is { } p && p.Connection == conn ? p : conn.Polls.FirstOrDefault();
        _sendPacket = new SendPacketWindow
        {
            DataContext = new PacketBuilderViewModel(conn, defaults),
            Title = $"Send Packet · {conn.Name}",
        };
        _sendPacket.Closed += (_, _) => _sendPacket = null;
        _sendPacket.Show(this);
    }
}
