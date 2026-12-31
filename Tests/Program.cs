using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BambuBar.Core.Camera;
using P2SMonitor.Camera;
using P2SMonitor.Connection;
using P2SMonitor.Localization;
using P2SMonitor.Telemetry;

CheckLocalization();
CheckReports();
Console.WriteLine("OK: telemetry, partial updates, estimated finish, temperatures, and AMS.");
CheckPrintEvents();
await CheckCommandsAsync();
CheckCameraFrames();

if (args is ["--decoder", var executable])
{
    foreach (var (sourceRate, expectedFrames) in new[] { (15, 15), (30, 30), (60, 30) })
        await CheckDecoderAsync(executable, sourceRate, expectedFrames);
}
else if (args is ["--live", var address])
{
    await CheckPrinterAsync(address);
}
else if (args.Length != 0)
{
    throw new ArgumentException("Options: --decoder <ffmpeg-path> or --live <ip-address>.");
}

static void CheckLocalization()
{
    var manager = new ResourceManager("P2SMonitor.Localization.Strings", typeof(Localizer).Assembly);
    var english = manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)
        ?? throw new Exception("English resources missing.");
    var french = manager.GetResourceSet(CultureInfo.GetCultureInfo("fr"), createIfNotExists: true, tryParents: false)
        ?? throw new Exception("French resources missing.");
    var englishKeys = english.Cast<DictionaryEntry>().Select(item => (string)item.Key).Order(StringComparer.Ordinal);
    var frenchKeys = french.Cast<DictionaryEntry>().Select(item => (string)item.Key).Order(StringComparer.Ordinal);
    Require(englishKeys.SequenceEqual(frenchKeys), "matching English and French resource keys");
    foreach (string key in englishKeys)
    {
        string? defaultText = english.GetString(key);
        string? translatedText = french.GetString(key);
        Require(!string.IsNullOrWhiteSpace(defaultText) && !string.IsNullOrWhiteSpace(translatedText)
            && CompositeFormat.Parse(defaultText).MinimumArgumentCount == CompositeFormat.Parse(translatedText).MinimumArgumentCount,
            $"translation and format arguments for {key}");
    }

    var text = Localizer.Current;
    Require(text.LanguageCode == "en" && text["Bed"] == "Bed", "English default");
    try
    {
        text.Select("fr", remember: false);
        Require(text["Bed"] == "Plateau" && text.Format("TemperaturePrecise", 32.5) == "32,5 °C",
            "French strings and numeric formatting");
        text.Select("en", remember: false);
        Require(text["Bed"] == "Bed" && text.Format("TemperaturePrecise", 32.5) == "32.5 °C",
            "switch back to English");
    }
    finally { text.Select("en", remember: false); }

    Console.WriteLine("OK: English and French resources and language switching.");
}

static void CheckReports()
{
    var report = new PrinterReport();
    var now = new DateTimeOffset(2026, 12, 30, 18, 30, 0, TimeSpan.Zero);
    var first = Apply(report, now, """
        {"print":{"command":"push_status","msg":0,"gcode_state":"RUNNING","subtask_id":"1",
          "subtask_name":"enclosure.gcode.3mf","mc_percent":42,"mc_remaining_time":"36",
          "layer_num":90,"total_layer_num":215,"nozzle_temper":221,"nozzle_target_temper":220,
          "device":{"bed":{"info":{"temp":3932220}},"ctc":{"info":{"temp":34}},"extruder":{"info":[{"id":0,"snow":1}]}},
          "ams":{"ams_exist_bits":"1","tray_exist_bits":"3","tray_now":"1","ams":[
            {"id":"0","humidity_raw":"18","temp":"32.1","tray":[
              {"id":"0","tray_type":"PLA","tray_color":"E85D44FF","remain":45},
              {"id":"1","tray_type":"PETG","tray_color":"412690FF","remain":60}]}]},
          "ipcam":{"rtsp_url":"disable"}}}
        """);
    Require(first is { Job: "enclosure", Layer: 90, EstimatedEnd: not null, CameraAvailable: false }, "initial report");
    Require(first.EstimatedEnd == now.AddMinutes(36), "estimated finish");
    Require(first.Nozzle is { Current: 221, Target: 220 } && first.Bed is { Current: 60, Target: 60 }
        && first.Chamber is { Current: 34 }, "sensors");
    var ams = first.Ams.Single();
    Require(ams is { Humidity: 18, Temperature: 32.1 } && ams.Spools[1] is { Active: true, RemainingPercent: 60 },
        "AMS and active spool");

    var second = Apply(report, now.AddSeconds(4), """
        {"print":{"command":"push_status","msg":1,"mc_percent":43,
          "ams":{"ams":[{"id":0,"tray":[{"id":1,"remain":57}]}]}}}
        """);
    Require(second.Progress == 43 && second.EstimatedEnd == first.EstimatedEnd && second.Nozzle == first.Nozzle,
        "merged updates and stable estimated finish");
    Require(second.Ams[0].Spools.Count == 2 && second.Ams[0].Spools[1] is { RemainingPercent: 57, Material: "PETG" },
        "single-slot update");

    var paused = Apply(report, now.AddMinutes(1), """{"print":{"gcode_state":"PAUSE","msg":1}}""");
    Require(paused.State == PrintState.Paused && paused.EstimatedEnd is null && paused.RemainingMinutes == 36,
        "paused print without an estimated finish");
    var resumed = Apply(report, now.AddMinutes(2), """{"print":{"gcode_state":"RUNNING","msg":1}}""");
    Require(resumed.EstimatedEnd == now.AddMinutes(38), "resumed print");
    var unplugged = Apply(report, now.AddMinutes(3), """{"print":{"ams":{"ams_exist_bits":"0"},"msg":1}}""");
    Require(unplugged.Ams.Count == 0, "disconnected AMS");
    var finished = Apply(report, now.AddMinutes(4), """{"print":{"msg":0,"gcode_state":"FINISH","mc_percent":100}}""");
    Require(finished.State == PrintState.Finished && finished.Progress == 100 && finished.EstimatedEnd is null
        && finished.Ams.Count == 0 && finished.Nozzle is null, "complete finish report");
    Require(report.Apply("""{"print":{"command":"pause","gcode_state":"PAUSE"}}"""u8, now) is null,
        "ignored command acknowledgements");
    Require(report.Apply("{"u8, now) is null, "ignored incomplete report");
}

static PrinterSnapshot Apply(PrinterReport report, DateTimeOffset now, string json) =>
    report.Apply(Encoding.UTF8.GetBytes(json), now) ?? throw new Exception("The report was ignored.");

static void CheckPrintEvents()
{
    var report = new PrinterReport();
    var journal = new PrintJournal();
    var time = DateTimeOffset.UtcNow;
    journal.Observe(Apply(report, time, """{"print":{"gcode_state":"IDLE","msg":0}}"""));
    var heating = Apply(report, time.AddSeconds(1),
        """{"print":{"gcode_state":"PREPARE","task_id":"1","subtask_name":"test.3mf","stg_cur":2,"lights_report":[{"node":"chamber_light","mode":"off"}]}}""");
    Require(heating is { Phase: PrintPhase.HeatingBed, LightOn: false, RunId: not null } &&
        journal.Observe(heating)?.Kind == PrintEventKind.Started, "observed start and phase");
    var printing = Apply(report, time.AddSeconds(2),
        """{"print":{"gcode_state":"RUNNING","stg_cur":0,"lights_report":[{"node":"chamber_light2","mode":"on"}]}}""");
    Require(printing.RunId == heating.RunId && printing.LightOn == false && journal.Observe(printing) is null,
        "light delta and prep-to-print transition");
    var paused = Apply(report, time.AddSeconds(3), """{"print":{"gcode_state":"PAUSE","stg_cur":6}}""");
    Require(paused is { Phase: PrintPhase.FilamentRunout, NeedsAttention: true } &&
        journal.Observe(paused)?.Kind == PrintEventKind.Paused &&
        !PrinterCommands.CanApply(PrinterAction.Resume, paused), "filament intervention while paused");
    Require(journal.Observe(paused) is null, "duplicate reports do not repeat events");
    var resumed = Apply(report, time.AddSeconds(4), """{"print":{"gcode_state":"RUNNING","stg_cur":0}}""");
    Require(journal.Observe(resumed)?.Kind == PrintEventKind.Resumed, "observed resume");
    var finished = Apply(report, time.AddSeconds(5), """{"print":{"gcode_state":"FINISH","msg":0}}""");
    Require(journal.Observe(finished) is { Kind: PrintEventKind.Finished, Job: "test" }, "observed finish keeps job name");
    journal.StartObservation();
    Require(journal.Observe(finished) is null && journal.LatestFirst.Count() == 4, "reconnect does not repeat finish");

    var next = Apply(report, time.AddSeconds(6),
        """{"print":{"gcode_state":"RUNNING","task_id":"2","subtask_name":"test.3mf"}}""");
    Require(next.RunId.HasValue && next.RunId != finished.RunId, "different run with same filename");
    Console.WriteLine("OK: phase and light telemetry, print identity, and event history.");
}

static async Task CheckCommandsAsync()
{
    Require(new PrinterSettings(System.Net.IPAddress.Loopback, "22E0000000000", "testcode").AllowControl,
        "local controls enabled on automatic connection");
    var sent = new List<string>();
    var controls = new PrinterCommands((message, _) =>
    {
        sent.Add(message);
        return Task.FromResult(true);
    });
    var printing = new PrinterSnapshot
    {
        RunId = Guid.NewGuid(), Job = "test plate", State = PrintState.Printing, ReceivedAt = DateTimeOffset.UtcNow, LightOn = false
    };
    Require(await controls.SendAsync(PrinterAction.Pause, printing, default) == CommandResult.Unavailable &&
        sent.Count == 0, "no command before a report");
    controls.Observe(printing with { ReceivedAt = printing.ReceivedAt.AddMinutes(-1) });
    Require(await controls.SendAsync(PrinterAction.Pause, printing, default) == CommandResult.Unavailable &&
        sent.Count == 0, "stale report blocks commands");
    controls.Observe(printing);
    Require(await controls.SendAsync(PrinterAction.Stop, printing with { RunId = Guid.NewGuid() }, default)
        == CommandResult.Unavailable && sent.Count == 0, "confirmation for a different job blocks cancel");

    var pause = controls.SendAsync(PrinterAction.Pause, printing, default);
    using var payload = JsonDocument.Parse(sent.Single());
    var print = payload.RootElement.GetProperty("print");
    Require(print.GetProperty("command").GetString() == "pause", "pause request");
    string sequence = print.GetProperty("sequence_id").GetString()!;
    controls.ObserveReply(Encoding.UTF8.GetBytes($$"""{"print":{"command":"pause","sequence_id":"{{sequence}}","result":"success"} }"""));
    Require(!pause.IsCompleted && await controls.SendAsync(PrinterAction.LightOn, printing, default)
        == CommandResult.Unavailable && sent.Count == 1, "acknowledgement alone is insufficient and requests cannot overlap");
    var paused = printing with { State = PrintState.Paused };
    controls.Observe(paused);
    Require(await pause == CommandResult.Confirmed, "pause confirmed by state");

    var resume = controls.SendAsync(PrinterAction.Resume, paused, default);
    using var resumePayload = JsonDocument.Parse(sent[^1]);
    var resumeSequence = resumePayload.RootElement.GetProperty("print").GetProperty("sequence_id").GetString();
    controls.ObserveReply(Encoding.UTF8.GetBytes($$"""{"print":{"command":"resume","sequence_id":"{{resumeSequence}}","result":"fail"} }"""));
    Require(await resume == CommandResult.Rejected, "explicit printer rejection");

    var light = controls.SendAsync(PrinterAction.LightOn, paused, default);
    using var lightPayload = JsonDocument.Parse(sent[^1]);
    Require(lightPayload.RootElement.GetProperty("system").GetProperty("led_mode").GetString() == "on",
        "explicit light setting");
    controls.Observe(paused with { LightOn = true });
    Require(await light == CommandResult.Confirmed, "light confirmed by telemetry");

    using var abort = new CancellationTokenSource();
    var cancel = controls.SendAsync(PrinterAction.Stop, paused, abort.Token);
    using var stopPayload = JsonDocument.Parse(sent[^1]);
    Require(stopPayload.RootElement.GetProperty("print").GetProperty("command").GetString() == "stop", "cancel request");
    abort.Cancel();
    Require(await cancel == CommandResult.Unconfirmed, "canceled wait leaves printer state unconfirmed");
    var resumeOnDisconnect = controls.SendAsync(PrinterAction.Resume, paused, default);
    controls.Disconnect();
    Require(await resumeOnDisconnect == CommandResult.Unconfirmed &&
        await controls.SendAsync(PrinterAction.Resume, paused, default) == CommandResult.Unavailable,
        "disconnect releases a pending command and blocks resends");
    Require(sent.Count == 5, "no implicit retry of a command");
    Console.WriteLine("OK: local control payloads, fresh job checks, telemetry confirmations, and single-send behavior.");
}

static void CheckCameraFrames()
{
    var camera = new LatestCameraFrame(1);
    byte[] decoderBuffer = [1];
    Require(camera.Offer(decoderBuffer), "first frame schedules a render");
    decoderBuffer[0] = 2;
    Require(!camera.Offer(decoderBuffer), "a busy UI keeps a single render queued");
    byte[] rendered = camera.Take();
    Require(rendered[0] == 2, "the next render takes the latest frame");

    decoderBuffer[0] = 3;
    Require(camera.Offer(decoderBuffer) && rendered[0] == 2, "decoding does not overwrite the buffer being displayed");
    decoderBuffer[0] = 4;
    Require(!camera.Offer(decoderBuffer) && camera.Take()[0] == 4, "queue draining stays current after a delay");
    Console.WriteLine("OK: camera frame coalescing while the UI is busy.");
}

static async Task CheckDecoderAsync(string executable, int sourceRate, int expectedFrames)
{
    var info = new ProcessStartInfo(Path.GetFullPath(executable))
    {
        UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
    };
    foreach (var argument in new[]
    {
        "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc2=size=320x180:rate={sourceRate}",
        "-c:v", "libx264", "-threads", "1", "-tune", "zerolatency", "-t", "1", "-f", "h264", "pipe:1"
    })
        info.ArgumentList.Add(argument);

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    using var process = Process.Start(info) ?? throw new Exception("Could not generate the test stream.");
    using var buffer = new MemoryStream();
    await process.StandardOutput.BaseStream.CopyToAsync(buffer, deadline.Token);
    await process.WaitForExitAsync(deadline.Token);
    Require(process.ExitCode == 0, "H.264 generation");

    var raw = buffer.ToArray();
    var segments = SplitAnnexB(raw);
    var videoFormat = VideoFormat.Create(VideoCodec.H264,
        [segments.First(segment => (segment[0] & 31) == 7), segments.First(segment => (segment[0] & 31) == 8)]);
    Require(videoFormat is { Width: 320, Height: 180 }, "stream parameters");
    var frames = Channel.CreateUnbounded<VideoFrame>();
    await frames.Writer.WriteAsync(new VideoFrame(raw, true, 0, videoFormat!), deadline.Token);
    frames.Writer.Complete();
    int pictures = 0;
    await LiveCamera.DecodeAsync(executable, frames.Reader, (pixels, _) =>
    {
        Require(pixels.Length == LiveCamera.Stride * LiveCamera.Height, "frame size");
        pictures++;
        return Task.CompletedTask;
    }, deadline.Token);
    Require(pictures == expectedFrames, $"{sourceRate} fps input should yield {expectedFrames} frames, got {pictures}");
    Console.WriteLine($"OK: H.264 camera decoding at {sourceRate} fps yields {pictures} frames.");
}

static List<byte[]> SplitAnnexB(byte[] bytes)
{
    var starts = new List<(int Prefix, int Data)>();
    for (int i = 0; i + 3 < bytes.Length; i++)
    {
        if (bytes[i] != 0 || bytes[i + 1] != 0) continue;
        if (bytes[i + 2] == 1) starts.Add((i, i + 3));
        else if (bytes[i + 2] == 0 && bytes[i + 3] == 1) { starts.Add((i, i + 4)); i++; }
    }

    return starts.Select((start, index) => bytes[start.Data..(index + 1 < starts.Count ? starts[index + 1].Prefix : bytes.Length)])
        .Where(segment => segment.Length > 0).ToList();
}

static async Task CheckPrinterAsync(string address)
{
    var serial = StudioProfile.SelectedSerial();
    var code = serial is null ? null : StudioProfile.AccessCodeFor(serial);
    if (serial is null || code is null || !PrinterSettings.TryParseAddress(address, out var ip))
        throw new Exception("A local IP address and a Bambu Studio P2S profile are required.");

    var settings = new PrinterSettings(ip!, serial, code, allowControl: false);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
    var result = new TaskCompletionSource<PrinterSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reader = new PrinterMonitor(settings).WatchAsync(update =>
    {
        if (update.Snapshot is { Progress: not null, RemainingMinutes: not null } snapshot)
            result.TrySetResult(snapshot);
        else if (update.State == MonitorState.Unavailable)
            result.TrySetException(new Exception($"Printer connection failed: {update.Issue}."));
    }, deadline.Token);
    try
    {
        var snapshot = await result.Task.WaitAsync(deadline.Token);
        Console.WriteLine($"P2S: {snapshot.State}, {snapshot.Progress}%, {snapshot.RemainingMinutes} min, estimated finish {snapshot.EstimatedEnd:HH:mm}.");
        Console.WriteLine($"Sensors: nozzle {snapshot.Nozzle?.Current} °C, bed {snapshot.Bed?.Current} °C, chamber {snapshot.Chamber?.Current} °C.");
        Console.WriteLine($"AMS: {snapshot.Ams.Count} unit(s) and {snapshot.Ams.Sum(unit => unit.Spools.Count)} slot(s).");
        Console.WriteLine($"Local stream advertised: {snapshot.CameraAvailable?.ToString() ?? "unknown"}.");
    }
    finally
    {
        deadline.Cancel();
        await reader;
    }
}

static void Require(bool condition, string name)
{
    if (!condition) throw new Exception("Check failed: " + name);
}
