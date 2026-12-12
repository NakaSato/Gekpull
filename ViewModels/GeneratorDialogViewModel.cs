using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Gekpull.Simulator;

namespace Gekpull.ViewModels;

/// <summary>Editable copy of a <see cref="GeneratorSettings"/> for the generator dialog.</summary>
public partial class GeneratorDialogViewModel : ViewModelBase
{
    public GeneratorDialogViewModel(GeneratorSettings s, string target)
    {
        Target = target;
        Kind = s.Kind;
        Min = s.Min;
        Max = s.Max;
        Duration = s.Duration;
        Amplitude = s.Amplitude;
        Offset = s.Offset;
        Direction = s.Direction;
        End = s.End;
        Function = s.Function;
    }

    /// <summary>Which register is being edited, e.g. "Holding 12 · Float32".</summary>
    public string Target { get; }

    public GeneratorKind[] Kinds { get; } = Enum.GetValues<GeneratorKind>();
    public EasingDirection[] Directions { get; } = Enum.GetValues<EasingDirection>();
    public EndBehavior[] EndBehaviors { get; } = Enum.GetValues<EndBehavior>();
    public EasingFunction[] Functions { get; } = Enum.GetValues<EasingFunction>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesMinMax), nameof(UsesDuration), nameof(UsesSine), nameof(UsesShape),
        nameof(UsesFunction), nameof(DurationLabel), nameof(Hint), nameof(HasPreview))]
    public partial GeneratorKind Kind { get; set; }

    [ObservableProperty] public partial double Min { get; set; }
    [ObservableProperty] public partial double Max { get; set; }
    [ObservableProperty] public partial double Duration { get; set; }
    [ObservableProperty] public partial double Amplitude { get; set; }
    [ObservableProperty] public partial double Offset { get; set; }
    [ObservableProperty] public partial EasingDirection Direction { get; set; }
    [ObservableProperty] public partial EndBehavior End { get; set; }
    [ObservableProperty] public partial EasingFunction Function { get; set; }

    public bool UsesMinMax => Kind is GeneratorKind.Ramp or GeneratorKind.Random or GeneratorKind.Easing;
    public bool UsesDuration => Kind is GeneratorKind.Ramp or GeneratorKind.Sine or GeneratorKind.Easing;
    public bool UsesSine => Kind == GeneratorKind.Sine;
    public bool UsesShape => Kind is GeneratorKind.Ramp or GeneratorKind.Easing;
    public bool UsesFunction => Kind == GeneratorKind.Easing;
    public bool HasPreview => Kind != GeneratorKind.None;
    public string DurationLabel => Kind == GeneratorKind.Sine ? "Period (s)" : "Duration (s)";

    public string Hint => Kind switch
    {
        GeneratorKind.None => "The value stays as set by hand or by a master.",
        GeneratorKind.Ramp => "Goes linearly from Min to Max over the duration.",
        GeneratorKind.Sine => "Offset + Amplitude × sin(2πt / Period).",
        GeneratorKind.Random => "A new uniform random value between Min and Max every 100 ms.",
        GeneratorKind.Easing => "Moves between Min and Max along the easing curve over the duration.",
        _ => "",
    };

    /// <summary>Raised whenever a parameter changes, so the preview chart redraws.</summary>
    public event EventHandler? Changed;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Validates and builds the settings; null with <paramref name="error"/> when a value is out of range.</summary>
    public GeneratorSettings? TryBuild(out string error)
    {
        error = "";
        if (UsesDuration && !(Duration > 0 && Duration <= 86400))
            error = "Duration must be between 0 and 86400 s.";
        else if (UsesMinMax && !(double.IsFinite(Min) && double.IsFinite(Max)))
            error = "Min and Max must be numbers.";
        else if (UsesSine && !(double.IsFinite(Amplitude) && double.IsFinite(Offset)))
            error = "Amplitude and offset must be numbers.";
        if (error.Length > 0)
            return null;
        return Build();
    }

    /// <summary>Settings as currently entered (no validation), for the preview.</summary>
    public GeneratorSettings Build() => new()
    {
        Kind = Kind,
        Min = Min,
        Max = Max,
        Duration = Duration > 0 ? Duration : 1,
        Amplitude = Amplitude,
        Offset = Offset,
        Direction = Direction,
        End = End,
        Function = Function,
    };
}
