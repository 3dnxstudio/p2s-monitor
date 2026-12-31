using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P2SMonitor.Camera;
using P2SMonitor.Connection;
using P2SMonitor.Telemetry;
using P2SMonitor.Views;

namespace P2SMonitor;

public partial class MainWindow
{
    private enum CameraStage { Idle, Opening, Playing, Stopped, Failed }

    private PrinterSettings? lastSettings;
    private PrinterSnapshot? lastSnapshot;
    private MonitorUpdate monitorUpdate = new(MonitorState.Connecting);
    private bool telemetryStale;
    private bool changingMode;
    private CancellationTokenSource? telemetryStop;
    private Task? telemetryTask;
    private PrinterMonitor? printerMonitor;
    private CancellationTokenSource? cameraStop;
    private Task? cameraTask;
    private WriteableBitmap? liveBitmap;
    private CameraStage cameraStage;
    private CameraIssue cameraIssue;

    private async Task ResumeMonitoringAsync(string[] arguments)
    {
        int liveArgument = Array.IndexOf(arguments, "--live");
        var saved = PrinterPreferences.Load();
        bool explicitAddress = liveArgument >= 0 && liveArgument + 1 < arguments.Length;
        var address = explicitAddress ? arguments[liveArgument + 1] : saved?.Address;
        var serial = saved?.Address == address ? saved?.Serial : explicitAddress ? StudioProfile.SelectedSerial() : saved?.Serial;

        if (address is not null && serial is not null && PrinterSettings.IsSerial(serial)
            && PrinterSettings.TryParseAddress(address, out var parsed))
        {
            var remembered = saved?.Serial == serial ? saved.GetRememberedCode() : null;
            if ((remembered ?? StudioProfile.AccessCodeFor(serial)) is { } code)
            {
                await StartLiveAsync(new PrinterSettings(parsed!, serial, code, rememberCode: remembered is not null));
                return;
            }
        }
        if (liveArgument >= 0)
        {
            incompleteProfile = true;
            SetActivity(Text["IncompleteProfile"]);
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (changingMode) return;
        var dialog = new ConnectDialog(lastSettings) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Settings is { } settings)
            await StartLiveAsync(settings);
    }

    private async Task StartLiveAsync(PrinterSettings settings)
    {
        changingMode = true;
        ConnectButton.IsEnabled = CameraButton.IsEnabled = false;
        RefreshActionButtons();
        try
        {
            await StopLiveAsync();
            if (!IsLoaded) return;

            lastSettings = settings;
            demo.Stop();
            lastSnapshot = null;
            commandStatus = null;
            telemetryStale = false;
            incompleteProfile = false;
            monitorUpdate = new MonitorUpdate(MonitorState.Connecting);
            CameraButton.Visibility = Visibility.Visible;
            CameraClock.Visibility = Visibility.Collapsed;

            var source = new CancellationTokenSource();
            var monitor = new PrinterMonitor(settings);
            telemetryStop = source;
            printerMonitor = monitor;
            SetCameraStage(CameraStage.Idle);
            RefreshLanguage();
            telemetryTask = Task.Run(() => ReceiveTelemetryAsync(monitor, settings, source));
        }
        finally
        {
            changingMode = false;
            ConnectButton.IsEnabled = CameraButton.IsEnabled = true;
            RefreshActionButtons();
        }
    }

    private async Task ReceiveTelemetryAsync(PrinterMonitor monitor, PrinterSettings settings, CancellationTokenSource source)
    {
        bool saved = false;
        try
        {
            await monitor.WatchAsync(update =>
            {
                if (!saved && update.Snapshot is not null)
                {
                    PrinterPreferences.Save(settings);
                    saved = true;
                }
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(telemetryStop, source) && !source.IsCancellationRequested)
                        ApplyMonitorUpdate(update);
                }, DispatcherPriority.Background);
            }, source.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!source.IsCancellationRequested)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(telemetryStop, source))
                    ApplyMonitorUpdate(new MonitorUpdate(MonitorState.Unavailable, Issue: MonitorIssue.ReadInterrupted));
            }, DispatcherPriority.Background);
        }
    }

    private void ApplyMonitorUpdate(MonitorUpdate update)
    {
        monitorUpdate = update;
        if (update.Snapshot is { } snapshot)
        {
            lastSnapshot = snapshot;
            telemetryStale = false;
            PrintPanel.Render(snapshot);
            ObserveLiveEvent(snapshot);

            if (cameraStage == CameraStage.Idle) RefreshCameraText();
        }
        else if (update.State is MonitorState.Connecting or MonitorState.Reconnecting or MonitorState.Unavailable)
        {
            journal.StartObservation();
            telemetryStale = true;
            PrintPanel.Render(lastSnapshot, stale: lastSnapshot is not null);
        }
        RefreshActivity();
        RefreshActionButtons();
    }

    private void RefreshActivity()
    {
        var snapshot = lastSnapshot;
        string activity = monitorUpdate.State switch
        {
            MonitorState.Connecting => Text["Connecting"],
            MonitorState.Reconnecting => Text.Format("Reconnecting", Text.Format("Seconds", monitorUpdate.RetrySeconds)),
            MonitorState.Unavailable => Text[monitorUpdate.Issue switch
            {
                MonitorIssue.CertificateRejected => "PrinterCertificate",
                MonitorIssue.AccessDenied => "PrinterAuthentication",
                MonitorIssue.ReadInterrupted => "PrinterReadInterrupted",
                _ => "PrinterUnavailable"
            }],
            _ when snapshot is null => Text["WaitingForReport"],
            _ when telemetryStale => Text.Format("StaleActivity", ReportTime(snapshot)),
            _ => LiveActivity(snapshot)
        };
        SetActivity(commandStatus is { } status ? $"{Text[status]} · {activity}" : activity);
    }

    private static string ReportTime(PrinterSnapshot snapshot) =>
        snapshot.ReceivedAt.ToLocalTime().ToString("HH:mm:ss", Text.Culture);

    private static string LiveActivity(PrinterSnapshot snapshot)
    {
        var bits = new List<string> { Text.Format("LiveActivity", ReportTime(snapshot)) };
        if (snapshot.Speed is >= 1 and <= 4)
            bits.Add(Text[snapshot.Speed switch
            {
                1 => "SilentSpeed",
                2 => "StandardSpeed",
                3 => "SportSpeed",
                _ => "LudicrousSpeed"
            }]);
        if (snapshot.CoolingFan is { } fan) bits.Add(Text.Format("CoolingFan", fan));
        if (snapshot.Wifi is { } wifi) bits.Add($"Wi-Fi {wifi}");
        return string.Join(" · ", bits);
    }

    private void SetActivity(string text)
    {
        ActivityText.Text = text;
        ActivityText.ToolTip = text;
    }

    private async Task StopLiveAsync()
    {
        await StopCameraAsync();
        if (telemetryStop is not { } source) return;
        source.Cancel();
        if (telemetryTask is not null)
        {
            try { await telemetryTask; }
            catch (OperationCanceledException) { }
        }
        telemetryTask = null;
        telemetryStop = null;
        printerMonitor = null;
        source.Dispose();
    }

    private async void Camera_Click(object sender, RoutedEventArgs e)
    {
        if (changingMode || telemetryStop is null || lastSettings is null)
            return;

        if (cameraStop is not null)
        {
            CameraButton.IsEnabled = false;
            try { await StopCameraAsync(); }
            finally { CameraButton.IsEnabled = true; }
            SetCameraStage(CameraStage.Stopped);
            return;
        }

        var source = new CancellationTokenSource();
        cameraStop = source;
        SetCameraStage(CameraStage.Opening);
        var run = ReceiveCameraAsync(lastSettings, source);
        cameraTask = run;
        await run;
        if (!ReferenceEquals(cameraStop, source) || source.IsCancellationRequested) return;

        cameraStop = null;
        cameraTask = null;
        source.Dispose();
    }

    private async Task ReceiveCameraAsync(PrinterSettings settings, CancellationTokenSource source)
    {
        try
        {
            var camera = new LiveCamera(settings);
            var latestFrame = new LatestCameraFrame(LiveCamera.Stride * LiveCamera.Height);
            await Task.Run(() => camera.WatchAsync((pixels, stop) =>
            {
                if (latestFrame.Offer(pixels))
                    _ = Dispatcher.InvokeAsync(() => PresentCameraFrame(latestFrame, source, stop),
                        DispatcherPriority.Render, stop);
                return Task.CompletedTask;
            }, source.Token));
            if (!source.IsCancellationRequested) SetCameraStage(CameraStage.Failed, CameraIssue.Closed);
        }
        catch (Exception) when (source.IsCancellationRequested) { }
        catch (CameraDisplayException error) { SetCameraStage(CameraStage.Failed, error.Issue); }
        catch (Exception) { SetCameraStage(CameraStage.Failed, CameraIssue.Unavailable); }
    }

    private void PresentCameraFrame(LatestCameraFrame frame, CancellationTokenSource source, CancellationToken stop)
    {
        if (!ReferenceEquals(cameraStop, source) || stop.IsCancellationRequested) return;
        byte[] pixels = frame.Take();
        if (liveBitmap is null)
        {
            liveBitmap = new WriteableBitmap(LiveCamera.Width, LiveCamera.Height, 96, 96, PixelFormats.Bgra32, null);
            CameraView.ImageSource = liveBitmap;
            SetCameraStage(CameraStage.Playing);
        }

        if (!liveBitmap.TryLock(new Duration(TimeSpan.Zero))) return;
        try
        {
            liveBitmap.WritePixels(new Int32Rect(0, 0, LiveCamera.Width, LiveCamera.Height),
                pixels, LiveCamera.Stride, 0);
        }
        finally { liveBitmap.Unlock(); }
    }

    private async Task StopCameraAsync()
    {
        if (cameraStop is not { } source) return;
        var run = cameraTask;
        cameraStop = null;
        cameraTask = null;
        source.Cancel();
        if (run is not null) await run;
        source.Dispose();
        liveBitmap = null;
    }

    private void SetCameraStage(CameraStage stage, CameraIssue issue = CameraIssue.Unavailable)
    {
        cameraStage = stage;
        cameraIssue = issue;
        CameraView.Stretch = Stretch.Uniform;
        CameraView.Opacity = 1;
        if (stage != CameraStage.Playing)
        {
            liveBitmap = null;
            CameraView.ImageSource = null;
        }
        CameraNotice.Visibility = stage == CameraStage.Playing ? Visibility.Collapsed : Visibility.Visible;
        RefreshCameraText();
    }

    private void RefreshCameraText()
    {
        CameraBadge.Text = Text[cameraStage == CameraStage.Playing ? "LiveCamera" : "Camera"];
        CameraLiveDot.Visibility = cameraStage == CameraStage.Playing ? Visibility.Visible : Visibility.Collapsed;
        CameraButton.Content = Text[cameraStage switch
        {
            CameraStage.Opening or CameraStage.Playing => "CloseStream",
            CameraStage.Failed => "Retry",
            _ => "OpenStream"
        }];
        CameraMessage.Text = cameraStage switch
        {
            CameraStage.Opening => Text["CameraOpening"],
            CameraStage.Playing => "",
            CameraStage.Stopped => Text["CameraStopped"],
            CameraStage.Failed => Text["Camera" + cameraIssue],
            _ => Text[lastSnapshot?.CameraAvailable == false ? "CameraLiveviewUnavailable" : "CameraIdle"]
        };
    }
}
