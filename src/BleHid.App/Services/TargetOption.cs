using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BleHid.App.Services;

public enum TargetKind { Host, Local }

/// <summary>
/// One entry in the mutually exclusive list of places input can go: a bonded host,
/// this PC, or every host at once.
/// </summary>
public sealed class TargetOption : INotifyPropertyChanged
{
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public TargetKind Kind { get; init; }
    public string? DeviceId { get; init; }

    /// <summary>The host's name as it reports it; per-host settings are keyed by it.</summary>
    public string? HostName { get; init; }

    /// <summary>Settings keyed by name need one, so a host is offered them once its name is known.</summary>
    public bool HasHostSettings => Kind == TargetKind.Host && !string.IsNullOrWhiteSpace(HostName);

    private bool _isoKeySwap;
    public bool IsoKeySwap
    {
        get => _isoKeySwap;
        set
        {
            if (_isoKeySwap == value) return;
            _isoKeySwap = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsoKeySwap)));
        }
    }

    private bool _reverseScroll;
    public bool ReverseScroll
    {
        get => _reverseScroll;
        set
        {
            if (_reverseScroll == value) return;
            _reverseScroll = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReverseScroll)));
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
