using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using BleHid.App.Services;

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
    private void OnIsoSwapToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.ToggleSwitch toggle || toggle.DataContext is not TargetOption option) return;
        var wanted = toggle.IsChecked == true;
        if (wanted == option.IsoKeySwap) return;
        _service.SetIsoKeySwap(option, wanted);
        // If the save failed, put back what is actually saved without detaching the one-way binding.
        toggle.SetCurrentValue(Wpf.Ui.Controls.ToggleSwitch.IsCheckedProperty, option.IsoKeySwap);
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
