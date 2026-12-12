using System;
using Avalonia.Controls;
using Gekpull.ViewModels;

namespace Gekpull.Views;

public partial class MainWindow : Window
{
    private SendPacketWindow? _sendPacket;

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>Tools > Send Packet…: one non-modal builder window, reused while open.</summary>
    private void OnSendPacketClick(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel main)
            return;
        if (_sendPacket is null)
        {
            _sendPacket = new SendPacketWindow { DataContext = new PacketBuilderViewModel(main.Poll) };
            _sendPacket.Closed += (_, _) => _sendPacket = null;
            _sendPacket.Show(this);
        }
        else
        {
            _sendPacket.Activate();
        }
    }
}
