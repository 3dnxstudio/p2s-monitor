using System.Windows;
using P2SMonitor.Localization;
using P2SMonitor.Telemetry;

namespace P2SMonitor.Views;

public partial class HistoryDialog : Window
{
    internal HistoryDialog(IEnumerable<PrintEvent> entries, bool live, bool notify, Action<bool> setNotifications)
    {
        InitializeComponent();
        Notifications.IsChecked = notify;
        Notifications.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        Notifications.Checked += (_, _) => setNotifications(true);
        Notifications.Unchecked += (_, _) => setNotifications(false);
        var text = Localizer.Current;
        var rows = entries.Select(entry => new
        {
            Time = entry.At.ToLocalTime().ToString("g", text.Culture),
            Title = text["Event" + entry.Kind],
            Detail = EventDetail(entry)
        }).ToArray();
        History.ItemsSource = rows;
        History.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static string EventDetail(PrintEvent entry)
    {
        var text = Localizer.Current;
        return string.Join(" · ", new[]
        {
            entry.Job,
            entry.Phase is { } phase ? text["Phase" + phase] : null,
            entry.Error is { } error ? text.Format("PrintError", error) : null
        }.OfType<string>());
    }
}
