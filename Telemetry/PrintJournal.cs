using System.Text.Json;

namespace P2SMonitor.Telemetry;

internal enum PrintEventKind { Started, Paused, Resumed, Finished, Interrupted, Canceled, Attention }

internal sealed record PrintEvent(DateTimeOffset At, PrintEventKind Kind, string? Job,
    PrintPhase? Phase, uint? Error);

internal sealed class PrintJournal(string? path = null)
{
    private const int Capacity = 100;
    private readonly List<PrintEvent> entries = Load(path);
    private PrinterSnapshot? previous;

    public static PrintJournal OpenLocal() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2SMonitor", "history.json"));

    public IEnumerable<PrintEvent> LatestFirst => entries.AsEnumerable().Reverse();

    public void StartObservation() => previous = null;

    public PrintEvent? Observe(PrinterSnapshot report)
    {
        if (report.State == PrintState.Unknown) return null;
        var before = previous;
        previous = report;
        if (before is null) return null;

        bool sameRun = before.RunId.HasValue && before.RunId == report.RunId;
        PrintEventKind? kind = report.State switch
        {
            PrintState.Preparing or PrintState.Printing when !sameRun && report.IsActive => PrintEventKind.Started,
            PrintState.Paused when sameRun && before.State != PrintState.Paused => PrintEventKind.Paused,
            PrintState.Printing when sameRun && before.State == PrintState.Paused => PrintEventKind.Resumed,
            PrintState.Finished when sameRun && before.IsActive => PrintEventKind.Finished,
            PrintState.Failed or PrintState.Idle when sameRun && before.IsActive => PrintEventKind.Interrupted,
            PrintState.Canceled when sameRun && before.IsActive => PrintEventKind.Canceled,
            _ when report.NeedsAttention && (!before.NeedsAttention || before.PrintError != report.PrintError
                || before.Phase != report.Phase && report.State == PrintState.Paused) => PrintEventKind.Attention,
            _ => null
        };
        if (kind is null) return null;

        var entry = new PrintEvent(report.ReceivedAt, kind.Value, report.Job ?? (sameRun ? before.Job : null),
            report.Phase, report.PrintError);
        entries.Add(entry);
        if (entries.Count > Capacity) entries.RemoveAt(0);
        Save();
        return entry;
    }

    private static List<PrintEvent> Load(string? path)
    {
        if (path is null) return [];
        try { return (JsonSerializer.Deserialize<PrintEvent[]>(File.ReadAllText(path)) ?? []).TakeLast(Capacity).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void Save()
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staged, JsonSerializer.Serialize(entries));
                File.Move(staged, path, overwrite: true);
            }
            finally { File.Delete(staged); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
