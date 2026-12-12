using System.ComponentModel;

namespace Gekpull.ViewModels;

/// <summary>A view model shown as a closable document tab in the main window.</summary>
public interface IDocument : INotifyPropertyChanged
{
    /// <summary>Tab header text.</summary>
    string DocTitle { get; }
}

/// <summary>Connection/poll state shown as a coloured dot.</summary>
public enum Health { Idle, Ok, Warning, Error }
