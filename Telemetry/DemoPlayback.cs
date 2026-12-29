using System.Diagnostics;

namespace P2SMonitor.Telemetry;

internal sealed class DemoPlayback
{
    public const int Speed = 30;
    private const int TotalLayers = 216;
    private static readonly TimeSpan PrintDuration = TimeSpan.FromMinutes(144);
    private static readonly TimeSpan InitialElapsed = PrintDuration * .68;
    private static readonly AmsUnit[] DemoAms =
    [
        new(0, 18, null, 29, null,
        [
            new(0, "PLA", "Orange", "EE713E", 64, true, true),
            new(1, "PLA", "Blanc", "DDDCD6", 81, true, false),
            new(2, "PETG", "Bleu", "5791CD", 38, true, false),
            new(3, "", null, null, null, false, false)
        ])
    ];

    private readonly Stopwatch clock = new();
    private DateTimeOffset startedAt;

    public void Restart()
    {
        startedAt = DateTimeOffset.Now;
        clock.Restart();
    }

    public void Stop() => clock.Stop();

    public (PrinterSnapshot Snapshot, TimeSpan Remaining, int CameraFrame) Sample()
    {
        var elapsed = TimeSpan.FromTicks(Math.Min(clock.Elapsed.Ticks * Speed, (PrintDuration - InitialElapsed).Ticks));
        var printElapsed = InitialElapsed + elapsed;
        var progress = printElapsed / PrintDuration;
        var remaining = PrintDuration - printElapsed;
        var state = remaining == TimeSpan.Zero ? PrintState.Finished : PrintState.Printing;
        return (new PrinterSnapshot
        {
            ReceivedAt = startedAt + elapsed,
            State = state,
            Progress = (int)Math.Floor(progress * 100),
            EstimatedEnd = startedAt + (PrintDuration - InitialElapsed),
            RemainingMinutes = (int)Math.Ceiling(remaining.TotalMinutes),
            TotalLayers = TotalLayers,
            Layer = (int)(progress * TotalLayers),
            Nozzle = new Temperature(220, 220),
            Bed = new Temperature(60, 60),
            Chamber = new Temperature(36),
            Speed = 2,
            CoolingFan = 70,
            Ams = DemoAms
        }, remaining, (int)(clock.Elapsed.TotalSeconds / 1.5) % 2);
    }
}
