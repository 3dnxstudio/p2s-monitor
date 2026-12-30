using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using P2SMonitor.Telemetry;

namespace P2SMonitor.Connection;

internal enum PrinterAction { Pause, Resume, Stop, LightOn, LightOff }
internal enum CommandResult { Confirmed, Rejected, Unconfirmed, Unavailable }

internal sealed class PrinterCommands(Func<string, CancellationToken, Task<bool>> publish)
{
    private readonly object gate = new();
    private PrinterSnapshot? latest;
    private Pending? pending;
    private bool closed;

    public static bool CanApply(PrinterAction action, PrinterSnapshot state) => action switch
    {
        PrinterAction.Pause => state.RunId.HasValue && state.State == PrintState.Printing,
        PrinterAction.Resume => state.RunId.HasValue && state.State == PrintState.Paused && !state.NeedsAttention,
        PrinterAction.Stop => state.RunId.HasValue && state.IsActive && !string.IsNullOrWhiteSpace(state.Job),
        PrinterAction.LightOn => state.LightOn == false,
        PrinterAction.LightOff => state.LightOn == true,
        _ => false
    };

    public async Task<CommandResult> SendAsync(PrinterAction action, PrinterSnapshot expected, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        Pending? request = null;
        try
        {
            Task<bool> sent;
            lock (gate)
            {
                if (closed || stop.IsCancellationRequested || pending is not null || latest is not { } current
                    || DateTimeOffset.UtcNow - current.ReceivedAt > TimeSpan.FromSeconds(20)
                    || !CanApply(action, current) || !SameTarget(action, expected, current))
                    return CommandResult.Unavailable;

                string sequence = Random.Shared.Next(100_000_000, int.MaxValue).ToString(CultureInfo.InvariantCulture);
                pending = request = new Pending(action, current.RunId, sequence);
                sent = publish(request.Payload, deadline.Token);
            }

            if (!await sent.ConfigureAwait(false)) return CommandResult.Rejected;
            return await request.Completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException
            or OperationCanceledException or ObjectDisposedException
            || ex.GetType().Namespace?.StartsWith("MQTTnet", StringComparison.Ordinal) == true)
        {
            return CommandResult.Unconfirmed;
        }
        finally
        {
            lock (gate)
                if (request is not null && ReferenceEquals(request, pending))
                    pending = null;
        }
    }

    public void Observe(PrinterSnapshot report)
    {
        lock (gate)
        {
            if (closed) return;
            latest = report;
            if (pending is not { } request) return;
            if (!request.IsLight && request.RunId != report.RunId)
                request.Completion.TrySetResult(CommandResult.Unconfirmed);
            else if (request.Matches(report))
                request.Completion.TrySetResult(CommandResult.Confirmed);
        }
    }

    public void ObserveReply(ReadOnlySpan<byte> payload)
    {
        lock (gate)
        {
            if (pending is not { } request) return;
            try
            {
                var reader = new Utf8JsonReader(payload);
                using var document = JsonDocument.ParseValue(ref reader);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty(request.IsLight ? "system" : "print", out var message)
                    && message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("sequence_id", out var id) && id.ToString() == request.Sequence
                    && message.TryGetProperty("command", out var command) && command.ToString() == request.Name
                    && message.TryGetProperty("result", out var result)
                    && result.ToString().ToLowerInvariant() is "fail" or "failed" or "error" or "denied")
                    request.Completion.TrySetResult(CommandResult.Rejected);
            }
            catch (JsonException) { }
        }
    }

    public void Disconnect()
    {
        lock (gate)
        {
            closed = true;
            pending?.Completion.TrySetResult(CommandResult.Unconfirmed);
        }
    }

    private static bool SameTarget(PrinterAction action, PrinterSnapshot expected, PrinterSnapshot current) =>
        action is PrinterAction.LightOn or PrinterAction.LightOff
            ? expected.LightOn == current.LightOn
            : expected.RunId == current.RunId && expected.Job == current.Job;

    private sealed record Pending(PrinterAction Action, Guid? RunId, string Sequence)
    {
        public TaskCompletionSource<CommandResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsLight => Action is PrinterAction.LightOn or PrinterAction.LightOff;
        public string Name => Action switch
        {
            PrinterAction.Pause => "pause",
            PrinterAction.Resume => "resume",
            PrinterAction.Stop => "stop",
            _ => "ledctrl"
        };

        public string Payload => IsLight
            ? JsonSerializer.Serialize(new
            {
                system = new
                {
                    sequence_id = Sequence, command = Name, led_node = "chamber_light",
                    led_mode = Action == PrinterAction.LightOn ? "on" : "off",
                    led_on_time = 500, led_off_time = 500, loop_times = 0, interval_time = 0
                }
            })
            : JsonSerializer.Serialize(new { print = new { sequence_id = Sequence, command = Name } });

        public bool Matches(PrinterSnapshot snapshot) => Action switch
        {
            PrinterAction.Pause => snapshot.State == PrintState.Paused,
            PrinterAction.Resume => snapshot.State == PrintState.Printing,
            PrinterAction.Stop => snapshot.State is PrintState.Canceled or PrintState.Failed or PrintState.Idle,
            PrinterAction.LightOn => snapshot.LightOn == true,
            PrinterAction.LightOff => snapshot.LightOn == false,
            _ => false
        };
    }
}
