using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BleHid.Core;

/// <summary>
/// Captures local keyboard and mouse input via low-level hooks and translates it to HID reports.
/// Input is swallowed while capturing; Ctrl+Alt+Q releases it.
/// </summary>
public sealed class InputCapture : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;    private const int WH_MOUSE_LL = 14;
    private const int HC_ACTION = 0;
    private const uint LLMHF_INJECTED = 0x01;
    /// <summary>Set for keys that send an E0 prefix: the navigation cluster, Keypad Enter, Keypad /.</summary>
    private const uint LLKHF_EXTENDED = 0x01;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_C = 0x43, VK_D = 0x44, VK_K = 0x4B;
    // Marks keys sent with SendInput, so the hook lets them through instead of handling them twice.
    private static readonly IntPtr OwnInjectionMarker = 0x424C4548;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002;
    // Windows synthesizes this Left Control scan code for AltGr layouts. It is not a key press.
    private const uint AltGrSyntheticControlScanCode = 0x21D;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const uint WM_APP_REARM = 0x8001; // WM_APP + 1
    // After a focus change, on top of the immediate re-arm.
    private static readonly uint[] FollowUpRearmDelaysMs = [250, 750];

    private readonly HashSet<byte> _pressedUsages = [];
    private readonly HashSet<int> _pressedVirtualKeys = [];
    private readonly HashSet<int> _localPressedVirtualKeys = [];
    private LowLevelProc? _keyboardProc;
    private LowLevelProc? _mouseProc;
    private WinEventProc? _winEventProc;
    private TimerProc? _rearmTimerProc;
    private UIntPtr _rearmTimer;
    private int _followUpRearms;
    private IntPtr _keyboardHook, _mouseHook, _winEventHook;
    private Thread? _thread;
    private uint _threadId;
    private MouseButtons _buttons;
    private MouseButtons _localButtons;
    private int _centerX, _centerY;
    private int _keyboardEvents, _mouseEvents, _rearms;
    private bool _switchLatched;
    private bool _keyboardLatched;
    private HeldKey? _heldD;
    private readonly record struct HeldKey(uint ScanCode, bool Extended);
    private bool _capsLockSwitchLatched;
    private bool _localAltGrSyntheticControl;
    // Set from a settings-watcher thread while the hook thread reads it.
    private volatile StrongBox<Hotkey>? _toggleHotkey;
    private int _toggleLatchedKey;
    private volatile bool _passThrough;
    private volatile bool _running;
    // Swapped from the settings-watcher thread while the hook thread reads it, so the field has
    // to be volatile even though the reference assignment itself is atomic.
    private volatile ShakeGestureDetector? _gesture;
    // While input stays local the hook reports absolute positions, so the previous point is
    // needed to turn them into the deltas the gesture is built on.
    private int _lastLocalX, _lastLocalY;
    private bool _haveLocalPoint;
    private Func<int> _now = () => Environment.TickCount;

    public event Action<KeyModifiers, byte[]>? KeyboardReport;
    public event Action<MouseButtons, int, int, int>? MouseReport;
    public event Action? SwitchHostRequested;
    public event Action? StopRequested;
    /// <summary>The configured stop/start shortcut was pressed while input was redirected.</summary>
    public event Action? TogglePeripheralRequested;
    /// <summary>Ctrl+D+K was pressed: show or hide a host's on-screen keyboard.</summary>
    public event Action? OnScreenKeyboardRequested;
    public event Action<string>? Log;

    internal readonly record struct LocalKey(int VirtualKey, bool IsDown, uint ScanCode, bool Extended);

    /// <summary>Sends keys to Windows past this hook; true when all of them went. Replaced in tests.</summary>
    internal Func<IReadOnlyList<LocalKey>, bool> InjectLocalKeys { get; set; } = SendLocalKeys;

    private static bool SendLocalKeys(IReadOnlyList<LocalKey> keys)
    {
        var inputs = keys.Select(key => new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)key.VirtualKey,
                    wScan = (ushort)key.ScanCode,
                    dwFlags = (key.IsDown ? 0 : KEYEVENTF_KEYUP) | (key.Extended ? KEYEVENTF_EXTENDEDKEY : 0),
                    dwExtraInfo = OwnInjectionMarker
                }
            }
        }).ToArray();
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    public bool IsRunning => _running;

    public bool PassThrough => _passThrough;

    /// <summary>Lets local input through untouched; re-centres the cursor when redirect resumes
    /// so the first delta is not the distance the pointer travelled locally.</summary>
    public void SetPassThrough(bool value)
    {
        if (_passThrough == value) return;
        _passThrough = value;
        if (!value && _running) SetCursorPos(_centerX, _centerY);
        // Redirecting is when a grabbing app in front of us would keep the keyboard, so take the
        // head of the hook chain again. Hooks belong to the hook thread, so ask it to do it.
        if (!value && _running && _threadId != 0)
            PostThreadMessage(_threadId, WM_APP_REARM, IntPtr.Zero, IntPtr.Zero);
        // A target change invalidates gesture state: the shake that caused it is usually still
        // being performed, and local deltas need a fresh reference point either way.
        _gesture?.Reset();
        _haveLocalPoint = false;
    }

    /// <summary>
    /// Enables or disables the pointer switch gesture. When enabled, shaking the pointer back
    /// and forth cycles the target the same way the host-switch hotkey does. Pass null to disable.
    /// </summary>
    public void SetSwitchGesture(SwitchGestureOptions? options)
    {
        _gesture = options is { Enabled: true } ? new ShakeGestureDetector(options) : null;
        _haveLocalPoint = false;
    }

    /// <summary>
    /// The stop/start shortcut to catch while input is redirected; null disables it. In
    /// pass-through Windows sees the keys and delivers its registered hotkey instead.
    /// </summary>
    public void SetToggleHotkey(Hotkey? hotkey) =>
        _toggleHotkey = hotkey is { } value ? new StrongBox<Hotkey>(value) : null;

    /// <summary>Test hook: replaces the wall clock used by the switch gesture.</summary>
    internal void SetNow(Func<int> now) => _now = now;

    /// <summary>Logs every hook event and report; useful only for diagnosing delivery problems.</summary>
    public bool Verbose { get; init; }

    public int KeyboardEvents => _keyboardEvents;
    public int MouseEvents => _mouseEvents;
    public int Rearms => _rearms;

    public void Start()
    {
        if (_running) return;
        _running = true;
        // A Ctrl+D still undecided when capture last stopped must not replay on the next key.
        _heldD = null;

        // The hook reports physical pixels, but GetSystemMetrics/SetCursorPos are virtualised for a
        // DPI-unaware process. On a scaled display that mismatch adds a constant offset to every
        // delta and walks the remote pointer into a corner.
        if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
        {
            var error = Marshal.GetLastWin32Error();
            // ERROR_ACCESS_DENIED just means awareness was already set, which is fine.
            if (error != 5) Log?.Invoke($"  [hook] could not set DPI awareness (err {error}); pointer may drift on scaled displays");
        }

        _thread = new Thread(HookThread) { IsBackground = true, Name = "BleHid input capture" };
        // Must not be STA: an STA hook thread dispatches WinRT completions through the same
        // message pump the input callbacks saturate, which stalls GATT notifications for seconds.
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
    }

    private void HookThread()
    {
        _threadId = GetCurrentThreadId();

        // Default timer granularity is ~15.6 ms, too coarse to pace HID reports.
        timeBeginPeriod(1);

        _centerX = GetSystemMetrics(0) / 2;
        _centerY = GetSystemMetrics(1) / 2;
        if (!_passThrough) SetCursorPos(_centerX, _centerY);

        _keyboardProc = KeyboardHookProc;
        _mouseProc = MouseHookProc;

        var measureLatency = Environment.GetEnvironmentVariable("BLEHID_INPUT_TIMING") == "1";
        var localKeyboardTiming = new HookTiming();
        var remoteKeyboardTiming = new HookTiming();
        var localMouseTiming = new HookTiming();
        var remoteMouseTiming = new HookTiming();
        if (measureLatency)
        {
            _keyboardProc = MeasureHook(_keyboardProc,
                Marshal.OffsetOf<KBDLLHOOKSTRUCT>(nameof(KBDLLHOOKSTRUCT.time)).ToInt32(),
                localKeyboardTiming, remoteKeyboardTiming);
            _mouseProc = MeasureHook(_mouseProc,
                Marshal.OffsetOf<MSLLHOOKSTRUCT>(nameof(MSLLHOOKSTRUCT.time)).ToInt32(),
                localMouseTiming, remoteMouseTiming);
        }

        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        var keyboardError = Marshal.GetLastWin32Error();
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        var mouseError = Marshal.GetLastWin32Error();

        Log?.Invoke($"  [hook] keyboard=0x{_keyboardHook:x} (err {keyboardError}), mouse=0x{_mouseHook:x} (err {mouseError}), screen={GetSystemMetrics(0)}x{GetSystemMetrics(1)}, center={_centerX},{_centerY}");

        // Hook chains run newest-first, so apps that grab input (Windows App / mstsc, some games)
        // win simply by hooking after us. Re-installing on focus change puts us back in front.
        _winEventProc = ForegroundChanged;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _rearmTimerProc = FollowUpRearm;

        int result;
        while ((result = GetMessage(out var message, IntPtr.Zero, 0, 0)) > 0)
        {
            // Thread messages have no window to dispatch to.
            if (message.hwnd == IntPtr.Zero && message.message == WM_APP_REARM)
            {
                if (_running) Rearm("switching to a host");
                continue;
            }

            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        if (Verbose)
            Log?.Invoke($"  [hook] message loop exited ({result}), keyboard events={_keyboardEvents}, mouse events={_mouseEvents}, rearms={_rearms}");

        if (_rearmTimer != UIntPtr.Zero) KillTimer(IntPtr.Zero, _rearmTimer);
        _rearmTimer = UIntPtr.Zero;
        if (_winEventHook != IntPtr.Zero) UnhookWinEvent(_winEventHook);
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = _mouseHook = _winEventHook = IntPtr.Zero;
        timeEndPeriod(1);

        if (measureLatency)
        {
            var summary = new[]
            {
                $"local keyboard: {localKeyboardTiming}",
                $"local mouse: {localMouseTiming}",
                $"remote keyboard: {remoteKeyboardTiming}",
                $"remote mouse: {remoteMouseTiming}"
            };
            foreach (var line in summary) Log?.Invoke($"  [input timing] {line}");
            try
            {
                var path = AppPaths.InLogs($"input-timing-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.log");
                File.WriteAllLines(path, summary);
                Log?.Invoke($"  [input timing] saved to {path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log?.Invoke($"  [input timing] could not save summary: {ex.Message}");
            }
        }
    }

    private LowLevelProc MeasureHook(LowLevelProc callback, int timestampOffset,
        HookTiming localTiming, HookTiming remoteTiming) => (code, wParam, lParam) =>
    {
        if (code != HC_ACTION) return callback(code, wParam, lParam);

        var timing = _passThrough ? localTiming : remoteTiming;
        var observedTime = Environment.TickCount;
        var eventTime = Marshal.ReadInt32(lParam, timestampOffset);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return callback(code, wParam, lParam);
        }
        finally
        {
            timing.Record(eventTime, observedTime, Stopwatch.GetTimestamp() - started);
        }
    };

    internal sealed class HookTiming
    {
        public long Count { get; private set; }
        public long TotalEventAgeMs { get; private set; }
        public int MaxEventAgeMs { get; private set; }
        public long TotalCallbackTicks { get; private set; }
        public long MaxCallbackTicks { get; private set; }

        public void Record(int eventTime, int observedTime, long callbackTicks)
        {
            var eventAgeMs = Math.Max(0, unchecked(observedTime - eventTime));
            Count++;
            TotalEventAgeMs += eventAgeMs;
            MaxEventAgeMs = Math.Max(MaxEventAgeMs, eventAgeMs);
            TotalCallbackTicks += callbackTicks;
            MaxCallbackTicks = Math.Max(MaxCallbackTicks, callbackTicks);
        }

        public override string ToString()
        {
            var divisor = Math.Max(1, Count);
            var averageAgeMs = (double)TotalEventAgeMs / divisor;
            var averageCallbackMs = TotalCallbackTicks * 1000.0 / Stopwatch.Frequency / divisor;
            var maxCallbackMs = MaxCallbackTicks * 1000.0 / Stopwatch.Frequency;
            return FormattableString.Invariant($"events={Count}, event age avg/max={averageAgeMs:F2}/{MaxEventAgeMs} ms, hook+chain avg/max={averageCallbackMs:F3}/{maxCallbackMs:F3} ms");
        }
    }

    private void ForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int idObject, int idChild, uint thread, uint time)
    {
        if (!_running || idObject != 0 /* OBJID_WINDOW */) return;

        Rearm("focus change");
        // Apps that grab the keyboard (Windows App / mstsc full screen) can install their hook a
        // moment after they gain focus, which puts them back in front of ours. Re-installing
        // again shortly afterwards wins that race; a single immediate re-arm only sometimes did.
        _followUpRearms = 0;
        StartFollowUpTimer();
    }

    private void StartFollowUpTimer()
    {
        if (_rearmTimer != UIntPtr.Zero) KillTimer(IntPtr.Zero, _rearmTimer);
        var delay = FollowUpRearmDelaysMs[_followUpRearms];
        _rearmTimer = SetTimer(IntPtr.Zero, UIntPtr.Zero, delay, _rearmTimerProc!);
    }

    private void FollowUpRearm(IntPtr hwnd, uint message, UIntPtr id, uint time)
    {
        KillTimer(IntPtr.Zero, _rearmTimer);
        _rearmTimer = UIntPtr.Zero;
        if (!_running) return;

        Rearm("follow-up after focus change");
        if (++_followUpRearms < FollowUpRearmDelaysMs.Length) StartFollowUpTimer();
    }

    /// <summary>
    /// Re-installs both hooks so this process is at the head of the hook chains. The new hook
    /// goes in before the old one comes out: the other way round leaves a moment with no hook at
    /// all, and a key released then goes to the local window instead of the host, which keeps
    /// it held there. Both calls run on this thread, which isn't pumping messages meanwhile, so
    /// no event can reach both hooks. If installing fails, the old hook stays.
    /// </summary>
    private void Rearm(string reason)
    {
        var module = GetModuleHandle(null);
        var keyboardError = ReplaceHook(ref _keyboardHook, WH_KEYBOARD_LL, _keyboardProc!, module);
        var mouseError = ReplaceHook(ref _mouseHook, WH_MOUSE_LL, _mouseProc!, module);
        _rearms++;

        if (keyboardError != 0 || mouseError != 0)
            Log?.Invoke($"  [hook] re-arm failed: {reason} (keyboard err {keyboardError}, mouse err {mouseError}); kept the previous hook");
        else if (Verbose)
            Log?.Invoke($"  [hook] re-armed: {reason} (keyboard=0x{_keyboardHook:x}, mouse=0x{_mouseHook:x}, rearms={_rearms})");
    }

    /// <returns>0 on success, otherwise the Win32 error from installing the new hook.</returns>
    private static int ReplaceHook(ref IntPtr hook, int kind, LowLevelProc proc, IntPtr module)
    {
        var replacement = SetWindowsHookEx(kind, proc, module, 0);
        if (replacement == IntPtr.Zero) return Marshal.GetLastWin32Error();
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = replacement;
        return 0;
    }

    private IntPtr KeyboardHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code != HC_ACTION) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);

        var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        // Keys this class sent itself, already handled when they first arrived.
        if (data.dwExtraInfo == OwnInjectionMarker) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);

        var message = (int)wParam;
        var isDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
        var virtualKey = (int)data.vkCode;
        return HandleKeyboardEvent(virtualKey, isDown, data.scanCode, (data.flags & LLKHF_EXTENDED) != 0)
            ? (IntPtr)1
            : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>
    /// Scan code and the extended flag identify the physical key, which the virtual-key code
    /// alone cannot: Windows has already applied the local layout and Num Lock state.
    /// </summary>
    internal bool HandleKeyboardEvent(int virtualKey, bool isDown, uint scanCode = 0, bool extended = false)
    {
        // Ctrl+D is held back until the next key shows whether it starts Ctrl+D+C or Ctrl+D+K,
        // so the shortcuts don't leak Ctrl+D, which deletes the selection in File Explorer.
        if (_heldD is { } held)
        {
            if (isDown && virtualKey == VK_D) return true; // auto-repeat while undecided
            _heldD = null;
            if (!(isDown && virtualKey is VK_C or VK_K))
                return HandleAfterHeldD(held, virtualKey, isDown, scanCode, extended);
            // Completes a shortcut, so D is never delivered.
        }
        else if (isDown && virtualKey == VK_D && MayStartDShortcut())
        {
            _keyboardEvents++;
            _pressedVirtualKeys.Add(VK_D);
            _heldD = new HeldKey(scanCode, extended);
            return true;
        }

        return HandleKeyboardEventCore(virtualKey, isDown, scanCode, extended);
    }

    // Only plain Ctrl+D waits. With Shift, Alt or Win held it could be a stop and start
    // shortcut or AltGr, which should act on the press.
    private bool MayStartDShortcut() =>
        IsDown(0x11) && !IsDown(0x12) &&
        !_pressedVirtualKeys.Overlaps([0xA0, 0xA1, 0x5B, 0x5C, VK_D, VK_C, VK_K]);

    /// <summary>D turned out not to start a shortcut: delivers it, then the key that showed that.</summary>
    private bool HandleAfterHeldD(HeldKey held, int virtualKey, bool isDown, uint scanCode, bool extended)
    {
        var dGoesToWindows = !HandleKeyboardEventCore(VK_D, true, held.ScanCode, held.Extended);
        var swallowed = HandleKeyboardEventCore(virtualKey, isDown, scanCode, extended);
        if (!dGoesToWindows) return swallowed;

        // Windows hasn't seen D, and a key let through now would reach it first, so both are
        // sent again in order and this one is swallowed.
        var keys = new List<LocalKey> { new(VK_D, true, held.ScanCode, held.Extended) };
        if (!swallowed) keys.Add(new(virtualKey, isDown, scanCode, extended));
        if (InjectLocalKeys(keys)) return true;

        Log?.Invoke("  [hook] could not pass Ctrl+D on to this PC");
        return swallowed;
    }

    private bool HandleKeyboardEventCore(int virtualKey, bool isDown, uint scanCode, bool extended)
    {
        _keyboardEvents++;

        // AltGr arrives as a synthetic Left Control followed by Right Alt. Treating the fake
        // Control as physical sends Ctrl+AltGr to hosts and makes AltGr+Q match Ctrl+Alt+Q.
        if (virtualKey == VK_LCONTROL && scanCode == AltGrSyntheticControlScanCode)
            return HandleAltGrSyntheticControl(isDown);

        var releaseLocally = !isDown && _localPressedVirtualKeys.Remove(virtualKey);

        if (isDown) _pressedVirtualKeys.Add(virtualKey);
        else _pressedVirtualKeys.Remove(virtualKey);

        if (virtualKey == 0x14)
        {
            if (_capsLockSwitchLatched)
            {
                if (!isDown) _capsLockSwitchLatched = false;
                return !releaseLocally;
            }

            if (isDown && IsDown(0x11) && IsDown(0x12))
            {
                _capsLockSwitchLatched = true;
                RequestHostSwitch();
                return true;
            }
        }

        if (isDown && virtualKey == 0x51 && IsDown(0x11) && IsDown(0x12)) // Ctrl+Alt+Q
        {
            _pressedUsages.Clear();
            _pressedVirtualKeys.Clear();
            KeyboardReport?.Invoke(KeyModifiers.None, []);
            StopRequested?.Invoke();
            return true;
        }

        // Ctrl+D+C switches host. Latched so key auto-repeat cannot cycle past the target.
        if (!isDown && virtualKey is 0x44 or 0x43) _switchLatched = false;
        if (isDown && IsDown(0x11) && _pressedVirtualKeys.Contains(0x44) && _pressedVirtualKeys.Contains(0x43))
        {
            if (!_switchLatched)
            {
                _switchLatched = true;
                RequestHostSwitch();
            }
            return true;
        }

        // Ctrl+D+K shows or hides a host's on-screen keyboard, latched the same way. Not a
        // Ctrl+Alt chord, so it can't take a character from AltGr on any layout.
        if (!isDown && virtualKey is 0x44 or 0x4B) _keyboardLatched = false;
        if (isDown && IsDown(0x11) && _pressedVirtualKeys.Contains(0x44) && _pressedVirtualKeys.Contains(0x4B))
        {
            if (!_keyboardLatched)
            {
                _keyboardLatched = true;
                OnScreenKeyboardRequested?.Invoke();
            }
            return true;
        }

        // Latched until the key is released, so auto-repeat cannot stop and start again.
        if (_toggleLatchedKey != 0 && virtualKey == _toggleLatchedKey)
        {
            if (!isDown) _toggleLatchedKey = 0;
            return !releaseLocally;
        }

        if (isDown && !_passThrough && _toggleHotkey?.Value is { } toggle &&
            virtualKey == toggle.VirtualKey && CurrentHotkeyModifiers() == toggle.Modifiers)
        {
            _toggleLatchedKey = virtualKey;
            ReleaseHostInput();
            TogglePeripheralRequested?.Invoke();
            return true;
        }

        // Hotkeys stay live in pass-through, but nothing else is captured or swallowed.
        if (_passThrough)
        {
            if (isDown) _localPressedVirtualKeys.Add(virtualKey);
            return false;
        }

        if (VirtualKeyMap.TryGetUsage(virtualKey, scanCode, extended, out var usage))
        {
            if (isDown) _pressedUsages.Add(usage);
            else _pressedUsages.Remove(usage);
        }

        var modifiers = CurrentModifiers();
        var usages = _pressedUsages.Take(6).ToArray();
        if (Verbose && _keyboardEvents <= 20)
            Log?.Invoke($"  [key] vk=0x{virtualKey:x2} {(isDown ? "down" : "up")} -> mod=0x{(byte)modifiers:x2} usages=[{string.Join(" ", usages.Select(u => u.ToString("x2")))}]");

        KeyboardReport?.Invoke(modifiers, usages);
        return !releaseLocally;
    }

    /// <summary>
    /// Keeps the synthetic key out of HID and hotkey state, while still balancing any down
    /// event that Windows already received before capture took input away.
    /// </summary>
    private bool HandleAltGrSyntheticControl(bool isDown)
    {
        if (isDown)
        {
            if (!_passThrough) return true;
            _localAltGrSyntheticControl = true;
            return false;
        }

        var releaseLocally = _localAltGrSyntheticControl;
        _localAltGrSyntheticControl = false;
        return !releaseLocally;
    }

    private void RequestHostSwitch()
    {
        // Release everything held before the target changes. These reports are queued ahead of
        // the switch, so the outgoing host sees the release instead of being left with a key or
        // a mouse button stuck down.
        ReleaseHostInput();
        SwitchHostRequested?.Invoke();
    }

    private void ReleaseHostInput()
    {
        _pressedUsages.Clear();
        KeyboardReport?.Invoke(KeyModifiers.None, []);
        if (_buttons != MouseButtons.None)
        {
            _buttons = MouseButtons.None;
            MouseReport?.Invoke(_buttons, 0, 0, 0);
        }
    }

    /// <summary>
    /// Local side of the switch gesture: the hook reports absolute positions while input stays
    /// on this PC, so they are differenced into the deltas the recogniser expects.
    /// </summary>
    private void TrackLocalGesture(int x, int y)
    {
        if (_gesture is null) return;

        // The first move after a target change has no predecessor; differencing against a stale
        // point would manufacture one huge stroke.
        if (!_haveLocalPoint)
        {
            _lastLocalX = x;
            _lastLocalY = y;
            _haveLocalPoint = true;
            return;
        }

        var dx = x - _lastLocalX;
        var dy = y - _lastLocalY;
        _lastLocalX = x;
        _lastLocalY = y;
        TrackGesture(dx, dy);
    }

    /// <summary>
    /// Feeds one pointer delta to the switch gesture. Deltas are available whichever way input
    /// is flowing, so the same gesture works to hand input to a host and to take it back.
    /// </summary>
    internal void TrackGesture(int dx, int dy)
    {
        // Read once: the settings watcher can swap the detector out between the two uses.
        var gesture = _gesture;
        if (gesture is null || !gesture.Feed(dx, dy, _now())) return;
        if (Verbose) Log?.Invoke("  [gesture] shake detected - switching target");
        RequestHostSwitch();
    }

    internal bool HandleMouseButtonEvent(MouseButtons button, bool isDown)
    {
        var releaseLocally = !isDown && (_localButtons & button) != MouseButtons.None;
        if (!isDown) _localButtons &= ~button;

        if (_passThrough)
        {
            if (isDown) _localButtons |= button;
            return false;
        }

        _mouseEvents++;
        if (isDown) _buttons |= button;
        else _buttons &= ~button;
        MouseReport?.Invoke(_buttons, 0, 0, 0);
        return !releaseLocally;
    }

    private IntPtr MouseHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code != HC_ACTION) return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);

        var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        if ((data.flags & LLMHF_INJECTED) != 0)
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);

        var message = (int)wParam;
        var button = message switch
        {
            WM_LBUTTONDOWN or WM_LBUTTONUP => MouseButtons.Left,
            WM_RBUTTONDOWN or WM_RBUTTONUP => MouseButtons.Right,
            WM_MBUTTONDOWN or WM_MBUTTONUP => MouseButtons.Middle,
            _ => MouseButtons.None
        };
        if (button != MouseButtons.None)
        {
            var isDown = message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN;
            return HandleMouseButtonEvent(button, isDown)
                ? (IntPtr)1
                : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        if (_passThrough)
        {
            // Input stays local, but pointer motion still feeds the switch gesture so a shake
            // can hand input to a remote host.
            if ((int)wParam == WM_MOUSEMOVE) TrackLocalGesture(data.pt.x, data.pt.y);
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        _mouseEvents++;

        switch ((int)wParam)
        {
            case WM_MOUSEMOVE:
                var dx = data.pt.x - _centerX;
                var dy = data.pt.y - _centerY;
                if (dx != 0 || dy != 0)
                {
                    if (Verbose && _mouseEvents <= 10) Log?.Invoke($"  [mouse] move {dx},{dy}");
                    MouseReport?.Invoke(_buttons, dx, dy, 0);
                    SetCursorPos(_centerX, _centerY);
                    TrackGesture(dx, dy);
                }
                break;

            case WM_MOUSEWHEEL:
                var notches = (short)((data.mouseData >> 16) & 0xFFFF) / 120;
                if (notches != 0) MouseReport?.Invoke(_buttons, 0, 0, notches);
                break;
        }

        return 1; // swallow locally
    }

    private bool IsDown(int virtualKey) => virtualKey switch
    {
        0x11 => _pressedVirtualKeys.Contains(0xA2) || _pressedVirtualKeys.Contains(0xA3),
        0x12 => _pressedVirtualKeys.Contains(0xA4) || _pressedVirtualKeys.Contains(0xA5),
        _ => _pressedVirtualKeys.Contains(virtualKey)
    };

    private KeyModifiers CurrentModifiers()
    {
        var modifiers = KeyModifiers.None;
        if (_pressedVirtualKeys.Contains(0xA0)) modifiers |= KeyModifiers.LeftShift;
        if (_pressedVirtualKeys.Contains(0xA1)) modifiers |= KeyModifiers.RightShift;
        if (_pressedVirtualKeys.Contains(0xA2)) modifiers |= KeyModifiers.LeftControl;
        if (_pressedVirtualKeys.Contains(0xA3)) modifiers |= KeyModifiers.RightControl;
        if (_pressedVirtualKeys.Contains(0xA4)) modifiers |= KeyModifiers.LeftAlt;
        if (_pressedVirtualKeys.Contains(0xA5)) modifiers |= KeyModifiers.RightAlt;
        if (_pressedVirtualKeys.Contains(0x5B)) modifiers |= KeyModifiers.LeftGui;
        if (_pressedVirtualKeys.Contains(0x5C)) modifiers |= KeyModifiers.RightGui;
        return modifiers;
    }

    private HotkeyModifiers CurrentHotkeyModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if (IsDown(0x11)) modifiers |= HotkeyModifiers.Control;
        if (IsDown(0x12)) modifiers |= HotkeyModifiers.Alt;
        if (_pressedVirtualKeys.Contains(0xA0) || _pressedVirtualKeys.Contains(0xA1)) modifiers |= HotkeyModifiers.Shift;
        if (_pressedVirtualKeys.Contains(0x5B) || _pressedVirtualKeys.Contains(0x5C)) modifiers |= HotkeyModifiers.Win;
        return modifiers;
    }

    public void Dispose() => Stop();

    private delegate IntPtr LowLevelProc(int code, IntPtr wParam, IntPtr lParam);

    private delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private delegate void TimerProc(IntPtr hwnd, uint message, UIntPtr idEvent, uint time);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, TimerProc lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    // MOUSEINPUT is the largest member, so it sets the size SendInput checks.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint cInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
