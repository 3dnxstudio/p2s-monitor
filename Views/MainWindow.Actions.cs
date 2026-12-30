using System.Windows;
using P2SMonitor.Connection;
using P2SMonitor.Telemetry;
using P2SMonitor.Views;
using Forms = System.Windows.Forms;

namespace P2SMonitor;

public partial class MainWindow
{
    private readonly PrintJournal journal = PrintJournal.OpenLocal();
    private readonly PrintJournal demoJournal = new();
    private Forms.NotifyIcon? notifications;
    private bool commandPending;
    private string? commandStatus;

    private async void Light_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = telemetryStop is null ? demo.Sample().Snapshot : lastSnapshot;
        if (snapshot?.LightOn is { } on)
            await SendActionAsync(on ? PrinterAction.LightOff : PrinterAction.LightOn, ConfirmAction);
    }

    private bool ConfirmAction(string title, string message, MessageBoxImage icon) =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, icon, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task SendActionAsync(PrinterAction action, Func<string, string, MessageBoxImage, bool> confirm)
    {
        if (commandPending || changingMode) return;
        var session = printerMonitor;
        var stop = telemetryStop?.Token;
        var snapshot = stop is null ? demo.Sample().Snapshot with { Job = Text["DemoJob"] } : lastSnapshot;
        if (snapshot is null || !PrinterCommands.CanApply(action, snapshot) ||
            stop.HasValue && (session is null || lastSettings?.AllowControl != true ||
                telemetryStale || monitorUpdate.State != MonitorState.Listening))
            return;

        var job = snapshot.Job ?? Text["CurrentPrint"];
        var (title, message) = action switch
        {
            PrinterAction.Pause => (Text["PausePrint"], Text.Format("ConfirmPause", job)),
            PrinterAction.Resume => (Text["ResumePrint"], Text.Format("ConfirmResume", job)),
            PrinterAction.Stop => (Text["StopPrint"], Text.Format("ConfirmStop", job)),
            PrinterAction.LightOn => (Text["LightOn"], Text["ConfirmLightOn"]),
            PrinterAction.LightOff => (Text["LightOff"], Text["ConfirmLightOff"]),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (!confirm(title, message, action == PrinterAction.Stop ? MessageBoxImage.Warning : MessageBoxImage.Question))
            return;
        if (commandPending || changingMode || !ReferenceEquals(session, printerMonitor)
            || stop is { IsCancellationRequested: true })
            return;

        if (session is null || stop is null)
        {
            if (!PrinterCommands.CanApply(action, demo.Sample().Snapshot with { Job = job })) return;
            switch (action)
            {
                case PrinterAction.Pause: demo.Stop(); break;
                case PrinterAction.Resume: demo.Resume(); break;
                case PrinterAction.Stop: demo.Cancel(); break;
                case PrinterAction.LightOn: demo.SetLight(true); break;
                case PrinterAction.LightOff: demo.SetLight(false); break;
            }
            RenderDemo();
            return;
        }

        commandPending = true;
        commandStatus = "CommandPending";
        RefreshActivity();
        RefreshActionButtons();
        var result = await session.SendAsync(action, snapshot, stop.Value);
        commandPending = false;
        commandStatus = result switch
        {
            CommandResult.Rejected => "CommandRejected",
            CommandResult.Unconfirmed => "CommandUnconfirmed",
            CommandResult.Unavailable => "CommandUnavailable",
            _ => null
        };
        if (ReferenceEquals(session, printerMonitor) && !stop.Value.IsCancellationRequested)
            RefreshActivity();
        RefreshActionButtons();
    }

    private void RefreshActionButtons(PrinterSnapshot? simulation = null)
    {
        bool live = telemetryStop is not null;
        var snapshot = live ? lastSnapshot : simulation ?? demo.Sample().Snapshot;
        bool enabled = !live || lastSettings?.AllowControl == true;
        bool busy = commandPending || changingMode || live && (telemetryStale || monitorUpdate.State != MonitorState.Listening);
        PrintPanel.PresentActions(enabled, busy);
        LightButton.Visibility = enabled && snapshot?.LightOn is not null ? Visibility.Visible : Visibility.Collapsed;
        LightButton.IsEnabled = !busy;
        string title = Text[snapshot?.LightOn == true ? "LightOff" : "LightOn"];
        LightButton.ToolTip = title;
        System.Windows.Automation.AutomationProperties.SetName(LightButton, title);
        LightIcon.Stroke = (System.Windows.Media.Brush)FindResource(snapshot?.LightOn == true ? "Accent" : "Muted");
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        bool live = telemetryStop is not null;
        var entries = live ? journal.LatestFirst : demoJournal.LatestFirst;
        var dialog = new HistoryDialog(entries, live, notifications is not null, SetNotifications) { Owner = this };
        dialog.ShowDialog();
    }

    private void SetNotifications(bool enabled)
    {
        if (enabled)
        {
            notifications ??= new Forms.NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Information,
                Text = "P2S Monitor",
                Visible = true
            };
        }
        else
        {
            notifications?.Dispose();
            notifications = null;
        }
    }

    private void ObserveLiveEvent(PrinterSnapshot report)
    {
        var entry = journal.Observe(report);
        if (notifications is null || entry is null) return;
        bool attention = entry.Kind is PrintEventKind.Attention or PrintEventKind.Interrupted
            || entry.Kind == PrintEventKind.Paused && report.NeedsAttention;
        if (attention || entry.Kind == PrintEventKind.Finished)
        {
            string title = Text["Event" + entry.Kind];
            string details = HistoryDialog.EventDetail(entry);
            notifications.ShowBalloonTip(5000, "P2S Monitor", details.Length > 0 ? $"{title} · {details}" : title,
                attention ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
        }
    }
}
