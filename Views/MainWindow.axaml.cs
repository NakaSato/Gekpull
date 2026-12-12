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

    public MainWindow()
    {
        InitializeComponent();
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
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.EditConnectionRequested += OnEditConnection;
            _vm.SendPacketRequested += OnSendPacket;
            _vm.OpenWorkspaceRequested += OnOpenWorkspace;
            _vm.SaveWorkspaceAsRequested += OnSaveWorkspaceAs;
            _vm.StartWriteLogRequested += OnChooseWriteLog;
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
