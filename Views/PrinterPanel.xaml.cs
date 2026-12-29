using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using P2SMonitor.Localization;
using P2SMonitor.Telemetry;

namespace P2SMonitor.Views;

public partial class PrinterPanel : UserControl
{
    private static readonly Brush Green = FrozenBrush("#A1E3B5");
    private static readonly Brush Amber = FrozenBrush("#FFB689");
    private static readonly Brush Red = FrozenBrush("#FF9793");
    private static readonly Brush Muted = FrozenBrush("#B0B5BF");
    private static readonly Brush White = FrozenBrush("#F6F4F2");
    private static readonly Brush Stock = FrozenBrush("#77B7CA");
    private static readonly Brush SlotBorder = FrozenBrush("#353D48");
    private static readonly Brush EmptySlot = FrozenBrush("#252B34");
    private static Localizer Text => Localizer.Current;
    private PrinterSnapshot? current;
    private int selectedAms;
    private IReadOnlyList<Spool> displayedSpools = [];
    private string? displayedLanguage;

    public PrinterPanel()
    {
        InitializeComponent();
        Render(null);
    }

    internal void Render(PrinterSnapshot? data, bool stale = false, TimeSpan? simulatedRemaining = null)
    {
        current = data;
        var state = data?.State ?? PrintState.Unknown;
        var (label, emphasis) = state switch
        {
            PrintState.Printing => ("Printing", Green),
            PrintState.Preparing => ("Preparing", Amber),
            PrintState.Paused => ("Paused", Amber),
            PrintState.Finished => ("Finished", Green),
            PrintState.Failed => ("Failed", Red),
            PrintState.Idle => ("Idle", Muted),
            _ => ("Waiting", Muted)
        };
        PrintStatus.Text = Text[stale ? "LastReport" : label];
        StatusDot.Fill = PrintStatus.Foreground = stale ? Muted : emphasis;
        JobName.Text = data?.Job ?? (data is null ? Text["WaitingForPrinter"] : "Bambu Lab P2S");
        JobName.ToolTip = data?.Job;
        PercentText.Text = data?.Progress?.ToString(Text.Culture) ?? "—";
        Progress.Value = data?.Progress ?? 0;
        PercentSymbol.Visibility = data?.Progress is null ? Visibility.Collapsed : Visibility.Visible;
        LayerText.Text = data is { Layer: { } layer, TotalLayers: { } total }
            ? Text.Format("Layer", layer, total) : "";

        var end = data?.EstimatedEnd?.ToLocalTime();
        FinishLabel.Text = Text[state == PrintState.Finished && end.HasValue ? "FinishedAt"
            : end is { } time && time.Date > DateTime.Today ? "EstimatedEndTomorrow" : "EstimatedEnd"];
        FinishTime.Text = end?.ToString("HH:mm", Text.Culture) ?? "—";
        Remaining.Text = simulatedRemaining is { } simulation
            ? simulation < TimeSpan.FromMinutes(1)
                ? Text.Format("Seconds", Math.Ceiling(simulation.TotalSeconds))
                : Duration((int)Math.Ceiling(simulation.TotalMinutes))
            : data?.RemainingMinutes is { } minutes ? Duration(minutes) : "—";

        PresentTemperature(Nozzle, data?.Nozzle);
        PresentTemperature(Bed, data?.Bed);
        PresentTemperature(Chamber, data?.Chamber);
        if (selectedAms >= AvailableUnits) selectedAms = 0;
        PresentAms();
    }

    private int AvailableUnits => (current?.Ams.Count ?? 0) + (current?.ExternalSpool?.Loaded == true ? 1 : 0);

    private void PresentAms()
    {
        NextAms.Content = $"{selectedAms + 1} / {AvailableUnits} ›";
        NextAms.Visibility = AvailableUnits > 1 ? Visibility.Visible : Visibility.Collapsed;
        IReadOnlyList<Spool> spools = [];
        if (current is not null && selectedAms < current.Ams.Count)
        {
            var unit = current.Ams[selectedAms];
            var details = new List<string> { unit.Id >= 128 ? $"AMS HT {unit.Id - 127}" : $"AMS {unit.Id + 1}" };
            if (unit.Temperature is { } temperature) details.Add(Text.Format("TemperaturePrecise", temperature));
            if (unit.DryingMinutes is { } drying) details.Add(Text.Format("Drying", Duration(drying)));
            AmsHeader.Text = string.Join(" · ", details);
            AmsHumidityValue.Text = unit.Humidity is { } humidity ? Text.Format("RelativeHumidity", humidity)
                : unit.HumidityLevel is { } level ? Text.Format("HumidityLevel", level) : "—";
            AmsHumidity.Visibility = Visibility.Visible;
            spools = unit.Spools;
        }
        else if (current?.ExternalSpool is { Loaded: true } external)
        {
            AmsHeader.Text = Text["ExternalSpool"];
            AmsHumidity.Visibility = Visibility.Collapsed;
            spools = [external];
        }
        else
        {
            AmsHeader.Text = Text["NoAmsData"];
            AmsHumidity.Visibility = Visibility.Collapsed;
        }

        if (displayedLanguage == Text.LanguageCode && displayedSpools.SequenceEqual(spools)) return;
        displayedLanguage = Text.LanguageCode;
        displayedSpools = spools;
        AmsSlots.ItemsSource = spools.Select(SlotCard).ToArray();
    }

    private void NextAms_Click(object sender, RoutedEventArgs e)
    {
        if (AvailableUnits < 2) return;
        selectedAms = (selectedAms + 1) % AvailableUnits;
        PresentAms();
    }

    internal static string Duration(int minutes) => minutes switch
    {
        < 60 => Text.Format("Minutes", minutes),
        _ => Text.Format("HoursMinutes", minutes / 60, minutes % 60)
    };

    private static void PresentTemperature(TextBlock label, Temperature? data)
    {
        label.Text = data is null ? "—" : Text.Format("Temperature", data.Current);
        label.ToolTip = data?.Target is { } target ? Text.Format("TemperatureTarget", target) : null;
    }

    private static SlotView SlotCard(Spool spool)
    {
        var name = spool.Loaded ? spool.Material.Length > 0 ? spool.Material : Text["Filament"] : Text["EmptySlot"];
        var detail = new List<string> { Text.Format("Slot", spool.Slot + 1), name };
        if (!string.IsNullOrWhiteSpace(spool.Product)) detail.Add(spool.Product);
        int? remaining = spool.RemainingPercent;
        if (remaining.HasValue) detail.Add(Text.Format("FilamentRemaining", remaining.Value));
        else if (spool.Loaded) detail.Add(Text["UnknownFilamentRemaining"]);
        if (spool.Active) detail.Add(Text["ActiveSpool"]);
        return new SlotView($"{spool.Slot + 1} {name}", string.Join(" · ", detail),
            spool.Loaded && spool.Color is { } color ? FrozenBrush("#" + color) : EmptySlot,
            spool.Active ? Amber : SlotBorder,
            remaining is { } percent ? Text.Format("Percent", percent) : "—", remaining ?? 0,
            remaining.HasValue ? White : Muted, spool.Active ? Amber : Stock,
            remaining.HasValue ? Visibility.Visible : Visibility.Hidden);
    }

    private static Brush FrozenBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private sealed record SlotView(string Text, string Detail, Brush Color, Brush Border,
        string RemainingText, int RemainingValue, Brush RemainingBrush, Brush MeterBrush, Visibility MeterVisibility);
}
