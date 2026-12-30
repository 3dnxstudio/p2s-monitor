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
            new(0, "PLA", null, "4DB8A6", 64, true, true),
            new(1, "PLA", "Blanc", "DDDCD6", 81, true, false),
            new(2, "PETG", "Bleu", "5791CD", 38, true, false),
            new(3, "", null, null, null, false, false)
        ])
    ];

    private readonly Stopwatch clock = new();
    private DateTimeOffset startedAt;
    private Guid runId;
    private bool canceled;
    private bool lightOn;

    public void Restart()
    {
        startedAt = DateTimeOffset.Now;
        runId = Guid.NewGuid();
        canceled = false;
        lightOn = true;
        clock.Restart();
    }

    public void Stop() => clock.Stop();
    public void Resume() => clock.Start();
    public void Cancel() { canceled = true; clock.Stop(); }
    public void SetLight(bool on) => lightOn = on;

    public (PrinterSnapshot Snapshot, TimeSpan Remaining, int CameraFrame) Sample()
    {
        var elapsed = TimeSpan.FromTicks(Math.Min(clock.Elapsed.Ticks * Speed, (PrintDuration - InitialElapsed).Ticks));
        var printElapsed = InitialElapsed + elapsed;
        var progress = printElapsed / PrintDuration;
        var remaining = PrintDuration - printElapsed;
        var state = canceled ? PrintState.Canceled : remaining == TimeSpan.Zero ? PrintState.Finished
            : clock.IsRunning ? PrintState.Printing : PrintState.Paused;
        return (new PrinterSnapshot
        {
            ReceivedAt = startedAt + elapsed,
            State = state,
            RunId = runId,
            Phase = state == PrintState.Printing && clock.Elapsed < TimeSpan.FromSeconds(4)
                ? PrintPhase.ChangingFilament : null,
            Progress = (int)Math.Floor(progress * 100),
            EstimatedEnd = state is PrintState.Printing or PrintState.Finished
                ? startedAt + (PrintDuration - InitialElapsed) : null,
            RemainingMinutes = canceled ? null : (int)Math.Ceiling(remaining.TotalMinutes),
            LightOn = lightOn,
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
