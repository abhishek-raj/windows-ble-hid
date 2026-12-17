using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using BleHid.Core;
using BleHid.Localization;

namespace BleHid.App.Services;

/// <summary>
/// Owns the peripheral for the lifetime of the app so every page observes one shared state.
/// </summary>
public sealed class PeripheralService : INotifyPropertyChanged
{
    private const int MaxLogLines = 500;

    public static PeripheralService Instance { get; } = new();

    private BleHidPeripheral? _peripheral;
    private CancellationTokenSource? _captureCancellation;
    private PeripheralToggleShortcut? _toggleShortcut;
    private string? _lastShortcutLog;
    private bool _rearmCaptureOnStart;
    private readonly DispatcherTimer _poll;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;

    private PeripheralService()
    {
        _poll = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _poll.Tick += (_, _) => RefreshCounters();
    }

    public ObservableCollection<string> Log { get; } = [];
    public ObservableCollection<HostTarget> Hosts { get; } = [];
    public ObservableCollection<TargetOption> Targets { get; } = [];

    private bool _applyingSelection;
    private bool _refreshingHosts;
    private int _pollTicks;
    // Null rather than empty: no hosts yet is a real signature the list still has to be built for.
    private string? _hostSignature;

    private bool _isRunning;
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    private bool _isCapturing;
    public bool IsCapturing { get => _isCapturing; private set => Set(ref _isCapturing, value); }

    private bool _inputLocal = true;

    /// <summary>
    /// In resident mode Ctrl+Alt+Q returns input to this PC without ending the session, so
    /// "capturing" and "actually driving a host" are different states. The UI shows this one.
    /// </summary>
    public bool IsRedirecting => IsCapturing && !_inputLocal;

    private bool _requireEncryption = true;
    public bool RequireEncryption
    {
        get => _requireEncryption;
        set => Set(ref _requireEncryption, value);
    }

    private int _pointerIntervalMs = 10;
    public int PointerIntervalMs { get => _pointerIntervalMs; set => Set(ref _pointerIntervalMs, value); }

    private int _linkIntervalMs;

    /// <summary>What the pump actually paces to: the host's negotiated interval or the minimum above.</summary>
    public int LinkIntervalMs { get => _linkIntervalMs; private set => Set(ref _linkIntervalMs, value); }

    private string _advertisementStatus = Loc.T("advertisement.stopped");
    public string AdvertisementStatus { get => _advertisementStatus; private set => Set(ref _advertisementStatus, value); }

    private int _keyboardSubscribers;
    public int KeyboardSubscribers { get => _keyboardSubscribers; private set => Set(ref _keyboardSubscribers, value); }

    private int _mouseSubscribers;
    public int MouseSubscribers { get => _mouseSubscribers; private set => Set(ref _mouseSubscribers, value); }

    private string _target = Loc.T("target.none");
    public string Target { get => _target; private set => Set(ref _target, value); }

    private bool _targetCapsLockOn;

    /// <summary>
    /// Lock-key state of the host receiving input, measured from its LED reports where the host
    /// sends them and inferred from forwarded keystrokes otherwise.
    /// </summary>
    public bool TargetCapsLockOn { get => _targetCapsLockOn; private set => Set(ref _targetCapsLockOn, value); }

    private string? _targetLockWarning;

    /// <summary>Null when nothing about the target's lock keys is worth saying.</summary>
    public string? TargetLockWarning { get => _targetLockWarning; private set => Set(ref _targetLockWarning, value); }

    public bool HasTargetLockWarning => TargetLockWarning is not null;

    /// <summary>Capture needs a subscribed host, so it stays disabled until one appears.</summary>
    public bool CanCapture => IsRunning && KeyboardSubscribers > 0;

    public async Task StartAsync()
    {
        if (IsRunning || IsBusy) return;
        IsBusy = true;
        BleHidPeripheral? peripheral = null;
        try
        {
            peripheral = new BleHidPeripheral(RequireEncryption);
            peripheral.Log += Append;
            peripheral.TargetChanged += OnTargetChanged;
            peripheral.CapsLockChanged += OnCapsLockChanged;
            peripheral.HostSettingsChanged += OnHostSettingsChanged;
            await Task.Run(peripheral.StartAsync);
            _peripheral = peripheral;
            IsRunning = true;
            // Without this the peripheral starts in broadcast mode and every report is duplicated
            // to all subscribed hosts, which is both surprising and slow.
            peripheral.SelectLocal();
            _poll.Start();
            RefreshCounters();
            await RefreshHostsAsync();
        }
        catch (Exception ex)
        {
            Append($"startup failed: {ex.Message}");
            _peripheral = null;
            IsRunning = false;
            // The peripheral owns a settings file watcher, so an abandoned one would keep firing.
            if (peripheral is not null)
            {
                peripheral.TargetChanged -= OnTargetChanged;
                peripheral.CapsLockChanged -= OnCapsLockChanged;
                peripheral.HostSettingsChanged -= OnHostSettingsChanged;
                try { await peripheral.DisposeAsync(); }
                catch (Exception disposeEx) { Append($"cleanup after failed start: {disposeEx.Message}"); }
                peripheral.Log -= Append;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning || IsBusy) return;
        IsBusy = true;
        try
        {
            _rearmCaptureOnStart = IsCapturing;
            await StopCaptureAsync();
            _poll.Stop();
            if (_peripheral is not null)
            {
                _peripheral.TargetChanged -= OnTargetChanged;
                _peripheral.HostSettingsChanged -= OnHostSettingsChanged;
                await _peripheral.DisposeAsync();
            }
            _peripheral = null;
            IsRunning = false;
            Hosts.Clear();
            Targets.Clear();
            _hostSignature = null;
            AdvertisementStatus = Loc.T("advertisement.stopped");
            KeyboardSubscribers = MouseSubscribers = 0;
            Target = Loc.T("target.none");
            Append("peripheral stopped");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public PeripheralToggleShortcut? ToggleShortcut => _toggleShortcut;

    /// <summary>Raised on the UI thread after the shortcut acted: whether it was running before, and is now.</summary>
    public event Action<bool, bool>? ToggledByShortcut;

    public void UseToggleShortcut(PeripheralToggleShortcut shortcut)
    {
        _toggleShortcut = shortcut;
        // The hook thread can raise Pressed, and it must never wait for a Bluetooth teardown.
        shortcut.Pressed += () => _dispatcher.BeginInvoke(() => _ = TogglePeripheralAsync());
        shortcut.Changed += () => _dispatcher.BeginInvoke(LogToggleShortcut);
        LogToggleShortcut();
    }

    /// <summary>
    /// The same full stop and start as the buttons. Capture that was armed when the peripheral
    /// stopped is re-armed, because with the window hidden the hotkeys are the only way back to a host.
    /// </summary>
    public async Task TogglePeripheralAsync()
    {
        if (IsBusy) return;
        var wasRunning = IsRunning;
        if (wasRunning)
        {
            await StopAsync();
        }
        else
        {
            await StartAsync();
            if (IsRunning && _rearmCaptureOnStart) await StartCaptureAsync(armEarly: true);
        }

        ToggledByShortcut?.Invoke(wasRunning, IsRunning);
    }

    private void LogToggleShortcut()
    {
        if (_toggleShortcut?.LogLine is not { } line || line == _lastShortcutLog) return;
        _lastShortcutLog = line;
        Append(line);
    }

    public async Task RefreshHostsAsync()
    {
        if (_peripheral is null || _refreshingHosts) return;
        _refreshingHosts = true;
        try
        {
            await _peripheral.RefreshHostNamesAsync();
            if (_peripheral is null) return;
            ApplyHostList();
        }
        finally
        {
            _refreshingHosts = false;
        }
    }

    /// <summary>Rebuilds the list when the hosts, their names or their order changed. UI thread only.</summary>
    private void ApplyHostList()
    {
        if (_peripheral is null) return;

        var signature = Signature(_peripheral);
        if (signature != _hostSignature)
        {
            Hosts.Clear();
            foreach (var host in _peripheral.Hosts()) Hosts.Add(host);
            _hostSignature = signature;
            RebuildTargets();
        }

        SyncTargetState();
    }

    public void Select(TargetOption option)
    {
        if (_peripheral is null || _applyingSelection) return;

        switch (option.Kind)
        {
            case TargetKind.Local:
                _peripheral.SelectLocal();
                break;
            default:
                // Indexes shift as hosts subscribe and drop, so the device id is the only stable handle.
                var index = IndexOf(option.DeviceId);
                if (index < 0)
                {
                    Append($"[host] {option.Title} is no longer subscribed");
                    _ = RefreshHostsAsync();
                    return;
                }

                _peripheral.SelectHost(index);
                break;
        }

        Target = DisplayText.Target(_peripheral);
        Append($"[host] -> {_peripheral.SelectedHostDisplay}");
        SyncSelection();
    }

    public void SetIsoKeySwap(TargetOption option, bool enabled)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        if (!_peripheral.SetIsoKeySwap(host, enabled, out var error))
            Append($"[host] could not save the ISO key swap: {error}");
        // Reflect what was actually saved, not what was clicked.
        option.IsoKeySwap = _peripheral.IsoKeySwapFor(host);
    }

    public void SetReverseScroll(TargetOption option, bool enabled)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        if (!_peripheral.SetReverseScroll(host, enabled, out var error))
            Append($"[host] could not save reverse scrolling: {error}");
        option.ReverseScroll = _peripheral.ReverseScrollFor(host);
    }

    public void SetIncludedInSwitching(TargetOption option, bool included)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        if (!_peripheral.SetIncludedInSwitching(host, included, out var error))
            Append($"[host] could not save the switching order: {error}");
        option.IncludedInSwitching = _peripheral.IsIncludedInSwitching(host);
    }

    public void SetShowKeyboardWhenAway(TargetOption option, bool enabled)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        if (!_peripheral.SetShowKeyboardWhenAway(host, enabled, out var error))
            Append($"[host] could not save the on-screen keyboard setting: {error}");
        option.ShowKeyboardWhenAway = _peripheral.ShowKeyboardWhenAwayFor(host);
    }

    /// <summary>Sends Eject to the device; the peripheral logs whether it went.</summary>
    public async Task ToggleOnScreenKeyboardAsync(TargetOption option)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        await _peripheral.ToggleOnScreenKeyboardAsync(host);
    }

    /// <summary>Moves a host and rebuilds the list in its new order before returning.</summary>
    public void MoveHost(TargetOption option, HostMove move)
    {
        if (_peripheral is null || option.Host is not { } host) return;
        if (!_peripheral.MoveHost(host, move, out var error))
            Append($"[host] could not save the switching order: {error}");
        ApplyHostList();
    }

    // The CLI or a hand edit can change the settings while the window is open.
    private void OnHostSettingsChanged()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(OnHostSettingsChanged);
            return;
        }

        if (_peripheral is null) return;
        foreach (var option in Targets)
        {
            if (option.Host is not { } host) continue;
            option.IsoKeySwap = _peripheral.IsoKeySwapFor(host);
            option.ReverseScroll = _peripheral.ReverseScrollFor(host);
            option.IncludedInSwitching = _peripheral.IsIncludedInSwitching(host);
            option.ShowKeyboardWhenAway = _peripheral.ShowKeyboardWhenAwayFor(host);
        }
        // A new order changes the host signature, which rebuilds the list in that order. Names
        // haven't changed, so this needs no name lookup and can run at once.
        ApplyHostList();
    }

    private int IndexOf(string? deviceId)
    {
        if (_peripheral is null || deviceId is null) return -1;
        var hosts = _peripheral.Hosts();
        for (var i = 0; i < hosts.Count; i++)
            if (string.Equals(hosts[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    // Friendly names resolve after a host subscribes, so they belong in the signature: that is
    // what lets the list correct itself instead of needing a refresh button.
    private static string Signature(BleHidPeripheral peripheral) =>
        string.Join('|', peripheral.Hosts().Select(h => $"{h.DeviceId}:{h.Name}"));

    private void RebuildTargets()
    {
        if (_peripheral is null) return;

        Targets.Clear();
        var hosts = _peripheral.Hosts();
        for (var i = 0; i < hosts.Count; i++)
        {
            Targets.Add(new TargetOption
            {
                Title = hosts[i].Name is { Length: > 0 } name ? name : hosts[i].Address,
                Detail = hosts[i].Address,
                Kind = TargetKind.Host,
                DeviceId = hosts[i].DeviceId,
                Host = hosts[i],
                CanMoveUp = i > 0,
                CanMoveDown = i < hosts.Count - 1,
                IsoKeySwap = _peripheral.IsoKeySwapFor(hosts[i]),
                ReverseScroll = _peripheral.ReverseScrollFor(hosts[i]),
                IncludedInSwitching = _peripheral.IsIncludedInSwitching(hosts[i]),
                ShowKeyboardWhenAway = _peripheral.ShowKeyboardWhenAwayFor(hosts[i])
            });
        }

        Targets.Add(new TargetOption
        {
            Title = Loc.T("app.target.thisPc.title"),
            Detail = Loc.T("app.target.thisPc.detail"),
            Kind = TargetKind.Local
        });

        SyncSelection();
    }

    private void SyncSelection()
    {
        if (_peripheral is null) return;

        // Writing IsSelected re-enters through the RadioButton's Checked event, so suppress it.
        _applyingSelection = true;
        try
        {
            foreach (var option in Targets)
            {
                option.IsSelected = option.Kind switch
                {
                    TargetKind.Local => _peripheral.IsLocalTarget,
                    _ => !_peripheral.IsLocalTarget && _peripheral.SelectedHostId == option.DeviceId
                };
            }
        }
        finally
        {
            _applyingSelection = false;
        }
    }

    /// <param name="armEarly">
    /// A tray launch has no window to press the toggle in, so it arms before any host has subscribed.
    /// </param>
    public async Task StartCaptureAsync(bool armEarly = false)
    {
        if (_peripheral is null || IsCapturing) return;
        if (!armEarly && !CanCapture) return;

        _captureCancellation = new CancellationTokenSource();
        IsCapturing = true;

        var peripheral = _peripheral;
        var token = _captureCancellation.Token;

        // Ctrl+Alt+Q ends the session, so the toggle has to follow the hotkey rather than the click.
        _ = Task.Run(async () =>
        {
            try
            {
                await CaptureSession.RunAsync(peripheral, Append, verbose: false, () => PointerIntervalMs,
                    stopEndsSession: true, token, _toggleShortcut);
            }
            catch (Exception ex)
            {
                Append($"capture error: {ex.Message}");
            }
            finally
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    IsCapturing = false;
                    SyncTargetState();
                    SyncSelection();
                });
            }
        });

        await Task.CompletedTask;
    }

    public async Task StopCaptureAsync()
    {
        if (!IsCapturing) return;
        _captureCancellation?.Cancel();
        // The hook thread unwinds asynchronously; the session's finally clause clears the flag.
        for (var i = 0; i < 50 && IsCapturing; i++) await Task.Delay(20);
    }

    /// <summary>
    /// Ctrl+D+C retargets from the hook thread, so the UI only learns about it here.
    /// </summary>
    private void OnTargetChanged()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(OnTargetChanged);
            return;
        }

        SyncTargetState();
        SyncSelection();
    }

    private void SyncTargetState()
    {
        if (_peripheral is null) return;

        if (_inputLocal != _peripheral.IsLocalTarget)
        {
            _inputLocal = _peripheral.IsLocalTarget;
            OnPropertyChanged(nameof(IsRedirecting));
        }

        Target = DisplayText.Target(_peripheral);
        TargetCapsLockOn = _peripheral.TargetCapsLockOn;
        SetLockWarning(DisplayText.LockAlert(_peripheral.TargetLockAlert));
    }

    private void SetLockWarning(string? warning)
    {
        if (TargetLockWarning == warning) return;
        TargetLockWarning = warning;
        OnPropertyChanged(nameof(HasTargetLockWarning));
    }

    // An LED report can arrive between polls, and a stale lock warning is worse than none.
    private void OnCapsLockChanged()
    {
        if (_peripheral is null) return;
        TargetCapsLockOn = _peripheral.TargetCapsLockOn;
        SetLockWarning(DisplayText.LockAlert(_peripheral.TargetLockAlert));
    }

    private void RefreshCounters()
    {
        if (_peripheral is null) return;
        AdvertisementStatus = DisplayText.Advertisement(_peripheral.AdvertisementStatus);
        KeyboardSubscribers = _peripheral.SubscribedKeyboardClients;
        MouseSubscribers = _peripheral.SubscribedMouseClients;
        // Ctrl+D+C changes the target without going through the UI, so mirror it back.
        SyncTargetState();
        LinkIntervalMs = _peripheral.MouseReportIntervalMs(PointerIntervalMs);

        // Hosts subscribe long after the peripheral starts, so the list cannot be built only once.
        _pollTicks++;
        if (Signature(_peripheral) != _hostSignature || _pollTicks % 5 == 0) _ = RefreshHostsAsync();
        else SyncSelection();

        OnPropertyChanged(nameof(CanCapture));
    }

    private void Append(string message)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => Append(message));
            return;
        }

        Log.Add($"{DateTime.Now:HH:mm:ss}  {message.TrimEnd()}");
        while (Log.Count > MaxLogLines) Log.RemoveAt(0);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
        if (name is nameof(IsRunning) or nameof(KeyboardSubscribers)) OnPropertyChanged(nameof(CanCapture));
        if (name is nameof(IsCapturing)) OnPropertyChanged(nameof(IsRedirecting));
    }
}
