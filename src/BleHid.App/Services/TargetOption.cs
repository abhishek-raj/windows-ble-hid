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

    /// <summary>The host behind a <see cref="TargetKind.Host"/> option; per-host settings are saved for it.</summary>
    public BleHid.Core.HostTarget? Host { get; init; }

    public bool HasHostSettings => Host is not null;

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
