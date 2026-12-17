using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BleHid.App.Services;
using BleHid.Core;
using BleHid.Localization;

namespace BleHid.App.Views;

public partial class CapturePage : Page
{
    private readonly PeripheralService _service = PeripheralService.Instance;

    public CapturePage()
    {
        InitializeComponent();
        DataContext = _service;
        _service.Hosts.CollectionChanged += OnHostsChanged;
        Unloaded += (_, _) => _service.Hosts.CollectionChanged -= OnHostsChanged;
        UpdateEmptyState();
    }

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void UpdateEmptyState() => NoHostsBar.IsOpen = _service.Hosts.Count == 0;

    private void OnTargetChecked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is TargetOption option) _service.Select(option);
    }

    // Checked/Unchecked rather than Click: UI Automation (Narrator, test tools) toggles without
    // raising Click. The binding and the snap-back below raise them too, but those already match
    // the saved state, so only a real change gets saved.
    private void OnIsoSwapToggled(object sender, RoutedEventArgs e) =>
        ApplyHostToggle(sender, option => option.IsoKeySwap, _service.SetIsoKeySwap);

    private void OnReverseScrollToggled(object sender, RoutedEventArgs e) =>
        ApplyHostToggle(sender, option => option.ReverseScroll, _service.SetReverseScroll);

    private void OnIncludeInSwitchingToggled(object sender, RoutedEventArgs e) =>
        ApplyHostToggle(sender, option => option.IncludedInSwitching, _service.SetIncludedInSwitching);

    private void OnShowKeyboardWhenAwayToggled(object sender, RoutedEventArgs e) =>
        ApplyHostToggle(sender, option => option.ShowKeyboardWhenAway, _service.SetShowKeyboardWhenAway);

    private async void OnToggleOnScreenKeyboard(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is TargetOption option)
            await _service.ToggleOnScreenKeyboardAsync(option);
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => Move(sender, HostMove.Up);

    private void OnMoveDown(object sender, RoutedEventArgs e) => Move(sender, HostMove.Down);

    /// <summary>
    /// Moving rebuilds every card, so the button that was pressed is gone. Puts focus back on
    /// the moved card, so the arrow can be pressed again, and tells Narrator where it went.
    /// </summary>
    private void Move(object sender, HostMove move)
    {
        if (((FrameworkElement)sender).DataContext is not TargetOption { DeviceId: { } deviceId } option) return;
        _service.MoveHost(option, move);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FocusMovedCard(deviceId, move));
    }

    private void FocusMovedCard(string deviceId, HostMove move)
    {
        var hosts = _service.Targets.Where(target => target.Host is not null).ToList();
        var index = hosts.FindIndex(target => target.DeviceId == deviceId);
        if (index < 0 || TargetList.ItemContainerGenerator.ContainerFromItem(hosts[index]) is not DependencyObject card) return;

        var arrows = Descendants(card).OfType<Wpf.Ui.Controls.Button>().Where(button => button.Tag is "Up" or "Down").ToList();
        var same = move == HostMove.Up ? "Up" : "Down";
        var target = arrows.FirstOrDefault(button => Equals(button.Tag, same) && button.IsEnabled)
                     ?? arrows.FirstOrDefault(button => button.IsEnabled);
        if (target is null) return;

        target.Focus();
        var peer = UIElementAutomationPeer.FromElement(target) ?? UIElementAutomationPeer.CreatePeerForElement(target);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.ImportantMostRecent,
            Loc.T("app.capture.moved", ("device", hosts[index].Title), ("position", index + 1), ("count", hosts.Count)),
            "BleHid.DeviceMoved");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void ApplyHostToggle(object sender, Func<TargetOption, bool> saved, Action<TargetOption, bool> save)
    {
        if (sender is not Wpf.Ui.Controls.ToggleSwitch toggle || toggle.DataContext is not TargetOption option) return;
        var wanted = toggle.IsChecked == true;
        if (wanted == saved(option)) return;
        try
        {
            save(option, wanted);
        }
        finally
        {
            // Whether the save failed or threw, show what is actually saved, without detaching
            // the one-way binding.
            toggle.SetCurrentValue(Wpf.Ui.Controls.ToggleSwitch.IsCheckedProperty, saved(option));
        }
    }

    private async void OnToggleCapture(object sender, RoutedEventArgs e)
    {
        if (_service.IsCapturing) await _service.StopCaptureAsync();
        else await _service.StartCaptureAsync();

        // Assigning IsChecked would replace the one-way binding and leave the switch deaf to
        // Ctrl+Alt+Q from then on; SetCurrentValue snaps it back without detaching.
        CaptureToggle.SetCurrentValue(Wpf.Ui.Controls.ToggleSwitch.IsCheckedProperty, _service.IsCapturing);
    }
}
