using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Gekpull.Models;
using Gekpull.Simulator;

namespace Gekpull.ViewModels;

/// <summary>One coil or discrete input in the simulator's bit grid. Clicking it sets the store.</summary>
public partial class SimBitViewModel : ViewModelBase
{
    private readonly SimPointSource<bool> _store;
    private bool _updating;

    public SimBitViewModel(SimPointSource<bool> store, ushort address)
    {
        _store = store;
        Address = address;
        WeakReferenceMessenger.Default.Register<SimBitViewModel, AddressModeChangedMessage>(this,
            static (b, _) => b.OnPropertyChanged(nameof(AddressText)));
    }

    public ushort Address { get; }
    public string AddressText => AddressDisplay.Format(AddressDisplay.Prefix(_store.Table), Address);

    [ObservableProperty] public partial bool IsOn { get; set; }

    partial void OnIsOnChanged(bool value)
    {
        if (!_updating && Address < _store.Count)
            _store.Set(Address, [value]);
    }

    /// <summary>Shows the stored value without writing it back.</summary>
    public void Show(bool on)
    {
        _updating = true;
        try { IsOn = on; }
        finally { _updating = false; }
    }
}

/// <summary>Sixteen bits of the grid, one row of the (virtualized) list.</summary>
public sealed class SimBitRowViewModel(ushort start, SimBitViewModel[] bits)
{
    public ushort Start { get; } = start;
    public SimBitViewModel[] Bits { get; } = bits;
    public string StartText => Bits.Length > 0 ? Bits[0].AddressText : "";
}
