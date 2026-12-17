using System.Threading.Channels;
using BleHid.Cli;
using BleHid.Core;
using BleHid.Localization;

ConsoleText.Initialize(args);

var requireEncryption = !args.Contains("--plain", StringComparer.OrdinalIgnoreCase);

bool Flag(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

if (Flag("--background")) return await BackgroundMode.RunAsync(requireEncryption);
if (Flag("--diagnose")) return await DiagnoseMode.RunAsync(requireEncryption);
if (Flag("--stop")) return BackgroundMode.Stop();
if (Flag("--install-autostart")) return BackgroundMode.InstallAutoStart(true);
if (Flag("--remove-autostart")) return BackgroundMode.InstallAutoStart(false);
if (Flag("--toggle-shortcut"))
{
    var index = Array.FindIndex(args, arg => arg.Equals("--toggle-shortcut", StringComparison.OrdinalIgnoreCase));
    var value = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[index + 1] : null;
    return BackgroundMode.ConfigureToggleShortcut(value);
}

// Only one process can publish the HID service; a second one makes the first one's advertisement
// abort. Held for the whole session so the desktop app and --background see this console too.
using var instance = new Mutex(true, SingleInstance.MutexName, out var ownsRadio);
if (!ownsRadio)
{
    Console.Error.WriteLine(Loc.T("cli.alreadyRunning"));
    return 1;
}

var peripheral = new BleHidPeripheral(requireEncryption);
peripheral.Log += message => Console.WriteLine(message);

// Hook callbacks must not block, so reports are queued and sent sequentially.
var sendQueue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
_ = Task.Run(async () =>
{
    await foreach (var work in sendQueue.Reader.ReadAllAsync())
    {
        try { await work(); }
        catch (Exception ex) { Console.WriteLine("  " + Loc.T("cli.sendError", ("message", ex.Message))); }
    }
});

var appearance = new AppearanceAdvertiser();
appearance.Log += message => Console.WriteLine(message);

// The desktop app (when told to take over) and --stop signal this. The prompt is blocked in
// ReadLine, so tear down here and end the process rather than waiting for the next command.
using var stopRequest = new EventWaitHandle(false, EventResetMode.ManualReset, SingleInstance.StopEventName);
// A named event that still exists ignores the initial state above, so the stop request that
// retired the previous owner would fire this one immediately.
stopRequest.Reset();
ThreadPool.RegisterWaitForSingleObject(stopRequest, (_, _) =>
{
    Console.WriteLine("\n" + Loc.T("cli.stoppedByRequest"));
    try
    {
        appearance.Dispose();
        peripheral.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
    }
    catch (Exception ex)
    {
        Console.WriteLine("  " + Loc.T("cli.error", ("message", ex.Message)));
    }
    Environment.Exit(0);
}, null, Timeout.Infinite, executeOnlyOnce: true);

Console.WriteLine(Loc.T("cli.starting") + "\n");

try
{
    await peripheral.StartAsync();
}
catch (Exception ex)
{
    Console.WriteLine("\n" + Loc.T("cli.startupFailed", ("message", ex.Message)));
    return 1;
}

Console.WriteLine();
Console.WriteLine(Loc.T("cli.ready.status", ("status", DisplayText.Advertisement(peripheral.AdvertisementStatus))));
Console.WriteLine(Loc.T("cli.ready.pair"));
// Wide enough for the longest command, host <n> move <up|down|first|last>.
const int HelpWidth = 36;
Console.WriteLine();
foreach (var (command, key) in new[]
{
    ("type <text>", "cli.help.type"),
    ("key <name>", "cli.help.key"),
    ("eject", "cli.help.eject"),
    ("move <dx> <dy>", "cli.help.move"),
    ("click <l|r|m>", "cli.help.click"),
    ("scroll <n>", "cli.help.scroll"),
    ("capture", "cli.help.capture"),
    ("capture verbose", "cli.help.captureVerbose"),
    ("capture <ms>", "cli.help.captureInterval"),
    ("host", "cli.help.host"),
    ("host <n|next|local|all>", "cli.help.hostSelect"),
    ("host <n> iso-swap <on|off>", "cli.help.isoSwap"),
    ("host <n> reverse-scroll <on|off>", "cli.help.reverseScroll"),
    ("host <n> switching <on|off>", "cli.help.hostSwitching"),
    ("host <n> show-keyboard <on|off>", "cli.help.hostShowKeyboard"),
    ("host <n> eject", "cli.help.hostEject"),
    ("host <n> move <up|down|first|last>", "cli.help.hostMove"),
    ("gesture", "cli.help.gesture"),
    ("gesture <on|off>", "cli.help.gestureToggle"),
    ("status", "cli.help.status"),
    ("peers", "cli.help.peers"),
    ("appearance", "cli.help.appearance"),
    ("burst <n>", "cli.help.burst"),
    ("watch <secs>", "cli.help.watch"),
    ("probe <uuid16>", "cli.help.probe"),
    ("l2cap", "cli.help.l2cap"),
    ("classic <on|off>", "cli.help.classic"),
    ("quit", "cli.help.quit")
})
    Console.WriteLine(ConsoleText.Help(command, key, width: HelpWidth));

Console.WriteLine();
Console.WriteLine(Loc.T("cli.help.whileCapturing"));
Console.WriteLine(ConsoleText.Help(Shortcuts.SwitchTarget, "cli.help.switchTarget", width: HelpWidth));
Console.WriteLine(ConsoleText.Help(Shortcuts.OnScreenKeyboard, "cli.help.onScreenKeyboard", width: HelpWidth));
Console.WriteLine();
Console.WriteLine(Loc.T("cli.help.backgroundTitle"));
foreach (var (option, key) in new[]
{
    ("--background", "cli.help.background"),
    ("--stop", "cli.help.stop"),
    ("--install-autostart", "cli.help.installAutostart"),
    ("--remove-autostart", "cli.help.removeAutostart"),
    ("--toggle-shortcut <keys>", "cli.help.toggleShortcut"),
    ("--lang <code>", "cli.help.lang")
})
    Console.WriteLine(ConsoleText.Help(option, key, width: HelpWidth));
Console.WriteLine();

while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine();
    if (line is null) break;

    var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) continue;

    var command = parts[0].ToLowerInvariant();
    var argument = parts.Length > 1 ? parts[1] : string.Empty;

    try
    {
        switch (command)
        {
            case "quit" or "exit":
                appearance.Dispose();
                await peripheral.DisposeAsync();
                return 0;

            case "appearance":
                appearance.Start();
                break;

            case "capture":
            {
                if (peripheral.SubscribedKeyboardClients == 0)
                {
                    Console.WriteLine("  " + Loc.T("cli.noSubscriber"));
                    break;
                }

                var captureArgs = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var verbose = captureArgs.Any(a => a.Equals("verbose", StringComparison.OrdinalIgnoreCase));
                // A BLE link carries one packet per connection interval, so reports are paced
                // to that rate; sending faster just queues in the controller and adds latency.
                var mouseIntervalMs = captureArgs.Select(a => int.TryParse(a, out var v) ? v : 0)
                                                 .FirstOrDefault(v => v > 0);
                if (mouseIntervalMs <= 0) mouseIntervalMs = 10;

                await CaptureSession.RunAsync(peripheral, Console.WriteLine, verbose, () => mouseIntervalMs,
                    stopEndsSession: true, CancellationToken.None);
                break;
            }

            case "classic":
            {
                if (argument is "off" or "on")
                {
                    var enable = argument == "on";
                    // Order matters: a non-connectable radio must already be non-discoverable.
                    if (enable)
                    {
                        Console.WriteLine($"  incoming connections -> on  (result {ClassicRadio.SetIncomingConnections(true)})");
                        Console.WriteLine($"  discoverable         -> on  (result {ClassicRadio.SetDiscoverable(true)})");
                    }
                    else
                    {
                        Console.WriteLine($"  discoverable         -> off (result {ClassicRadio.SetDiscoverable(false)})");
                        Console.WriteLine($"  incoming connections -> off (result {ClassicRadio.SetIncomingConnections(false)})");
                    }
                }
                Console.WriteLine($"  connectable  : {ClassicRadio.IsConnectable}");
                Console.WriteLine($"  discoverable : {ClassicRadio.IsDiscoverable}");
                break;
            }

            case "l2cap":
            {
                foreach (var result in L2capProbe.Run()) Console.WriteLine($"  {result}");
                break;
            }

            case "probe":
            {
                if (!ushort.TryParse(argument.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var uuid16))
                {
                    Console.WriteLine("  " + Loc.T("cli.usage.probe"));
                    break;
                }
                var (service, characteristic) = await ServiceProbe.TryCreateAsync(uuid16);
                Console.WriteLine($"  service 0x{uuid16:X4}: {service}");
                if (characteristic is not null) Console.WriteLine($"  service changed 0x2A05: {characteristic}");
                break;
            }

            case "watch":
            {
                var seconds = int.TryParse(argument, out var requested) && requested > 0 ? requested : 120;
                Console.WriteLine($"  watching for {seconds}s - reporting only changes");

                var clock = System.Diagnostics.Stopwatch.StartNew();
                var previous = string.Empty;
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    var connectedLe = await BluetoothDiagnostics.ListConnectedLeDevicesAsync();
                    var connectedClassic = await BluetoothDiagnostics.ListConnectedClassicDevicesAsync();
                    var snapshot = $"k={peripheral.SubscribedKeyboardClients} m={peripheral.SubscribedMouseClients}"
                                 + $" | LE: {string.Join(", ", connectedLe)} | classic: {string.Join(", ", connectedClassic)}";
                    if (snapshot != previous)
                    {
                        Console.WriteLine($"  [{clock.Elapsed:mm\\:ss}] {snapshot}");
                        previous = snapshot;
                    }
                    await Task.Delay(1000);
                }
                Console.WriteLine("  watch finished");
                break;
            }

            case "burst":
            {
                var count = int.TryParse(argument, out var parsed) ? parsed : 20;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (var i = 0; i < count; i++)
                {
                    var started = clock.ElapsedMilliseconds;
                    await peripheral.SendMouseAsync(MouseButtons.None, 5, 0, 0);
                    Console.WriteLine($"  notify {i}: {clock.ElapsedMilliseconds - started} ms");
                }
                Console.WriteLine($"  {count} notifies in {clock.ElapsedMilliseconds} ms");
                break;
            }

            case "host":
            {
                await peripheral.RefreshHostNamesAsync();
                var trimmed = argument.Trim();
                var hostArgs = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (hostArgs.Length >= 2 && hostArgs[1].ToLowerInvariant() is "iso-swap" or "reverse-scroll" or "switching" or "show-keyboard")
                {
                    var setting = hostArgs[1].ToLowerInvariant();
                    var settingHosts = peripheral.Hosts();
                    string? settingError = null;
                    bool Save(HostTarget host, bool on) => setting switch
                    {
                        "iso-swap" => peripheral.SetIsoKeySwap(host, on, out settingError),
                        "reverse-scroll" => peripheral.SetReverseScroll(host, on, out settingError),
                        "show-keyboard" => peripheral.SetShowKeyboardWhenAway(host, on, out settingError),
                        _ => peripheral.SetIncludedInSwitching(host, on, out settingError)
                    };

                    if (hostArgs.Length != 3 || hostArgs[2] is not ("on" or "off") || !int.TryParse(hostArgs[0], out var settingIndex))
                        Console.WriteLine("  " + Loc.T(setting switch
                        {
                            "iso-swap" => "cli.usage.isoSwap",
                            "reverse-scroll" => "cli.usage.reverseScroll",
                            "show-keyboard" => "cli.usage.showKeyboard",
                            _ => "cli.usage.hostSwitching"
                        }));
                    else if (settingIndex < 1 || settingIndex > settingHosts.Count)
                        Console.WriteLine("  " + Loc.T("cli.host.notFound"));
                    else if (!Save(settingHosts[settingIndex - 1], hostArgs[2] == "on"))
                        Console.WriteLine("  " + Loc.T("cli.host.settingSaveFailed", ("error", settingError)));
                    else
                        Console.WriteLine("  " + Loc.T(setting switch
                            {
                                "iso-swap" => "cli.host.isoSwapState",
                                "reverse-scroll" => "cli.host.reverseScrollState",
                                "show-keyboard" => "cli.host.showKeyboardState",
                                _ => "cli.host.switchingState"
                            },
                            ("host", settingHosts[settingIndex - 1].Display), ("state", Loc.T(hostArgs[2] == "on" ? "common.on" : "common.off"))));
                    break;
                }

                if (hostArgs.Length >= 2 && hostArgs[1].Equals("eject", StringComparison.OrdinalIgnoreCase))
                {
                    var ejectHosts = peripheral.Hosts();
                    if (hostArgs.Length != 2 || !int.TryParse(hostArgs[0], out var ejectIndex))
                        Console.WriteLine("  " + Loc.T("cli.usage.hostEject"));
                    else if (ejectIndex < 1 || ejectIndex > ejectHosts.Count)
                        Console.WriteLine("  " + Loc.T("cli.host.notFound"));
                    else
                        await peripheral.ToggleOnScreenKeyboardAsync(ejectHosts[ejectIndex - 1]);
                    break;
                }

                // After a move, falls through to the list so the new numbers are visible.
                if (hostArgs.Length >= 2 && hostArgs[1].Equals("move", StringComparison.OrdinalIgnoreCase))
                {
                    var moveHosts = peripheral.Hosts();
                    HostMove? move = hostArgs.Length == 3
                        ? hostArgs[2].ToLowerInvariant() switch
                        {
                            "up" => HostMove.Up,
                            "down" => HostMove.Down,
                            "first" => HostMove.First,
                            "last" => HostMove.Last,
                            _ => null
                        }
                        : null;
                    if (move is null || !int.TryParse(hostArgs[0], out var moveIndex))
                    {
                        Console.WriteLine("  " + Loc.T("cli.usage.hostMove"));
                        break;
                    }
                    if (moveIndex < 1 || moveIndex > moveHosts.Count)
                    {
                        Console.WriteLine("  " + Loc.T("cli.host.notFound"));
                        break;
                    }
                    if (!peripheral.MoveHost(moveHosts[moveIndex - 1], move.Value, out var moveError))
                    {
                        Console.WriteLine("  " + Loc.T("cli.host.settingSaveFailed", ("error", moveError)));
                        break;
                    }
                }
                else if (trimmed.Equals("next", StringComparison.OrdinalIgnoreCase))
                {
                    peripheral.SelectNextHost();
                    Console.WriteLine($"  -> {DisplayText.Target(peripheral)}");
                }
                else if (trimmed.Equals("local", StringComparison.OrdinalIgnoreCase))
                {
                    peripheral.SelectLocal();
                    Console.WriteLine($"  -> {DisplayText.Target(peripheral)}");
                }
                else if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    peripheral.SelectAllHosts();
                    Console.WriteLine($"  -> {DisplayText.Target(peripheral)}");
                }
                else if (int.TryParse(trimmed, out var index) && !peripheral.SelectHost(index - 1))
                    Console.WriteLine("  " + Loc.T("cli.host.notFound"));

                var hosts = peripheral.Hosts();
                Console.WriteLine("  " + Loc.T("cli.host.sendingTo", ("target", DisplayText.Target(peripheral))));
                for (var i = 0; i < hosts.Count; i++)
                {
                    var marker = hosts[i].DeviceId == peripheral.SelectedHostId ? "*" : " ";
                    var locks = DisplayText.LockAlert(BleHidPeripheral.LockAlertFor(
                        peripheral.LockKeysFor(hosts[i].DeviceId), peripheral.NumpadUsed(hosts[i].DeviceId)));
                    var note = locks is null
                        ? string.Empty
                        : "   " + (peripheral.LockKeysMeasured(hosts[i].DeviceId) ? locks : Loc.T("cli.host.inferred", ("locks", locks)));
                    if (peripheral.IsoKeySwapFor(hosts[i])) note += "   " + Loc.T("cli.host.isoSwapMarker");
                    if (peripheral.ReverseScrollFor(hosts[i])) note += "   " + Loc.T("cli.host.reverseScrollMarker");
                    if (peripheral.ShowKeyboardWhenAwayFor(hosts[i])) note += "   " + Loc.T("cli.host.showKeyboardMarker");
                    if (!peripheral.IsIncludedInSwitching(hosts[i])) note += "   " + Loc.T("cli.host.notInSwitchingMarker");
                    Console.WriteLine($"  {marker} {i + 1}. {hosts[i].Display}{note}");
                }
                if (hosts.Count == 0) Console.WriteLine("    " + Loc.T("cli.host.none"));
                break;
            }

            case "gesture":
            {
                var trimmed = argument.Trim();
                // Reload rather than cache, so tuning edited in the file by hand survives a toggle.
                var current = SwitchGestureOptions.Load(AppPaths.SwitchGestureConfig);

                if (trimmed is "on" or "off")
                {
                    var updated = current.WithEnabled(trimmed == "on");
                    if (!updated.TrySave(AppPaths.SwitchGestureConfig, out var error))
                    {
                        Console.WriteLine("  " + Loc.T("cli.gesture.saveFailed", ("error", error)));
                        break;
                    }
                    current = updated;
                }
                else if (trimmed.Length > 0)
                {
                    Console.WriteLine("  " + Loc.T("cli.usage.gesture"));
                    break;
                }

                Console.WriteLine("  " + Loc.T("cli.gesture.state", ("state", Loc.T(current.Enabled ? "common.on" : "common.off"))));
                Console.WriteLine("  " + Loc.T("cli.gesture.tuning", ("reversals", current.RequiredReversals), ("pixels", current.MinStrokePx), ("milliseconds", current.WindowMs)));
                if (current.Warning is { } warning) Console.WriteLine($"  {warning}");
                break;
            }

            case "status":
            {
                var lockKeys = peripheral.TargetLockKeys;
                var lockSource = Loc.T(peripheral.TargetLockKeysMeasured ? "cli.status.measured" : "cli.status.inferred");
                // Upper case marks the state that catches people out on a host they cannot see.
                var caps = Loc.T(lockKeys.HasFlag(LockKeys.CapsLock) ? "cli.status.onAlert" : "common.off");
                var num = Loc.T(lockKeys.HasFlag(LockKeys.NumLock) ? "common.on" : "cli.status.offAlert");
                foreach (var row in ConsoleText.Rows(
                             (Loc.T("cli.status.advertisement"), DisplayText.Advertisement(peripheral.AdvertisementStatus)),
                             (Loc.T("cli.status.appearance"), appearance.Status.ToString()),
                             (Loc.T("cli.status.keyboardSubscribers"), peripheral.SubscribedKeyboardClients.ToString()),
                             (Loc.T("cli.status.mouseSubscribers"), peripheral.SubscribedMouseClients.ToString()),
                             (Loc.T("cli.status.sendingTo"), DisplayText.Target(peripheral)),
                             (Loc.T("cli.status.capsLock"), $"{caps} ({lockSource})"),
                             (Loc.T("cli.status.numLock"), $"{num} ({lockSource})")))
                    Console.WriteLine(row);

                // BR/EDR links are usually incidental (CDP/Phone Link, audio) and unrelated to HID.
                var brEdrPeers = await BluetoothDiagnostics.ListConnectedClassicDevicesAsync();
                if (brEdrPeers.Count > 0)
                {
                    Console.WriteLine("  " + Loc.T("cli.status.brEdrPeers", ("count", brEdrPeers.Count)));
                    foreach (var peer in brEdrPeers) Console.WriteLine($"    {peer}");
                }
                break;
            }

            case "peers":
                var le = await BluetoothDiagnostics.ListConnectedLeDevicesAsync();
                var classic = await BluetoothDiagnostics.ListConnectedClassicDevicesAsync();
                Console.WriteLine($"  connected LE      ({le.Count}):");
                foreach (var device in le) Console.WriteLine($"    {device}");
                Console.WriteLine($"  connected classic ({classic.Count}):");
                foreach (var device in classic) Console.WriteLine($"    {device}");
                break;

            case "type":
                await TypeTextAsync(peripheral, argument);
                break;

            case "key":
                if (HidReports.NamedKeys.TryGetValue(argument.Trim(), out var usage))
                {
                    await peripheral.SendKeyboardAsync(KeyModifiers.None, usage);
                    await peripheral.ReleaseKeysAsync();
                }
                else Console.WriteLine("  " + Loc.T("cli.unknownKey", ("key", argument)));
                break;

            case "eject":
                // The peripheral logs where it went, or why it couldn't go anywhere.
                await peripheral.ToggleOnScreenKeyboardAsync();
                break;

            case "move":
                var deltas = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (deltas.Length == 2 && int.TryParse(deltas[0], out var dx) && int.TryParse(deltas[1], out var dy))
                    await peripheral.SendMouseAsync(MouseButtons.None, dx, dy, 0);
                else Console.WriteLine("  " + Loc.T("cli.usage.move"));
                break;

            case "click":
                var button = argument.Trim().ToLowerInvariant() switch
                {
                    "r" or "right" => MouseButtons.Right,
                    "m" or "middle" => MouseButtons.Middle,
                    _ => MouseButtons.Left
                };
                await peripheral.SendMouseAsync(button, 0, 0, 0);
                await peripheral.SendMouseAsync(MouseButtons.None, 0, 0, 0);
                break;

            case "scroll":
                if (int.TryParse(argument.Trim(), out var wheel))
                    await peripheral.SendMouseAsync(MouseButtons.None, 0, 0, wheel);
                else Console.WriteLine("  " + Loc.T("cli.usage.scroll"));
                break;

            default:
                Console.WriteLine("  " + Loc.T("cli.unknownCommand", ("command", command)));
                break;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine("  " + Loc.T("cli.error", ("message", ex.Message)));
    }
}

await peripheral.DisposeAsync();
appearance.Dispose();
return 0;

static async Task TypeTextAsync(BleHidPeripheral peripheral, string text)
{
    foreach (var character in text)
    {
        if (!HidReports.TryMapChar(character, out var usage, out var modifiers))
        {
            Console.WriteLine("  " + Loc.T("cli.type.skipped", ("character", character)));
            continue;
        }

        await peripheral.SendKeyboardAsync(modifiers, usage);
        await Task.Delay(8);
        await peripheral.ReleaseKeysAsync();
        await Task.Delay(8);
    }
}
