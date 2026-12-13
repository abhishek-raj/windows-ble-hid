using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BleHid.App.Services;
using BleHid.Localization;

namespace BleHid.App.Views;

public partial class StatusPage : Page
{
    private readonly PeripheralService _service = PeripheralService.Instance;
    private readonly DispatcherTimer _copyFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public StatusPage()
    {
        InitializeComponent();
        DataContext = _service;
        _service.Log.CollectionChanged += OnLogChanged;
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer.Stop();
            CopyLogFeedback.Visibility = Visibility.Collapsed;
        };
        Unloaded += (_, _) =>
        {
            _service.Log.CollectionChanged -= OnLogChanged;
            _copyFeedbackTimer.Stop();
        };
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add) LogScroller.ScrollToEnd();
    }

    private async void OnStart(object sender, System.Windows.RoutedEventArgs e) =>
        await _service.StartAsync();

    private async void OnStop(object sender, System.Windows.RoutedEventArgs e) =>
        await _service.StopAsync();

    private void OnCopyLog(object sender, RoutedEventArgs e)
    {
        bool copied;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _service.Log));
            copied = true;
        }
        // Another app can hold the clipboard open; WPF retries briefly, then gives up.
        catch (ExternalException)
        {
            copied = false;
        }

        CopyLogFeedback.Text = Loc.T(copied ? "app.status.copyLog.done" : "app.status.copyLog.failed");
        CopyLogFeedback.Visibility = Visibility.Visible;
        _copyFeedbackTimer.Stop();
        _copyFeedbackTimer.Start();
    }
}
