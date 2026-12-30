using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace P2SMonitor.Telemetry;

internal enum PrintState { Unknown, Idle, Preparing, Printing, Paused, Finished, Failed, Canceled }
internal enum PrintPhase
{
    Leveling, HeatingBed, ChangingFilament, HeatingNozzle, CalibratingFlow, CleaningNozzle,
    InspectingFirstLayer, FilamentRunout, AmsDisconnected, FirstLayerIssue, NozzleClog
}

internal sealed record Temperature(double Current, double? Target = null);

internal sealed record Spool(int Slot, string Material, string? Product, string? Color,
    int? RemainingPercent, bool Loaded, bool Active);

internal sealed record AmsUnit(int Id, int? Humidity, int? HumidityLevel, double? Temperature,
    int? DryingMinutes, IReadOnlyList<Spool> Spools);

internal sealed record PrinterSnapshot
{
    public required DateTimeOffset ReceivedAt { get; init; }
    public PrintState State { get; init; }
    public string? Job { get; init; }
    public Guid? RunId { get; init; }
    public PrintPhase? Phase { get; init; }
    public int? Progress { get; init; }
    public int? RemainingMinutes { get; init; }
    public DateTimeOffset? EstimatedEnd { get; init; }
    public int? Layer { get; init; }
    public int? TotalLayers { get; init; }
    public Temperature? Nozzle { get; init; }
    public Temperature? Bed { get; init; }
    public Temperature? Chamber { get; init; }
    public int? Speed { get; init; }
    public int? CoolingFan { get; init; }
    public string? Wifi { get; init; }
    public uint? PrintError { get; init; }
    public int AlertCount { get; init; }
    public bool? CameraAvailable { get; init; }
    public bool? LightOn { get; init; }
    public IReadOnlyList<AmsUnit> Ams { get; init; } = [];
    public Spool? ExternalSpool { get; init; }

    public bool IsActive => State is PrintState.Preparing or PrintState.Printing or PrintState.Paused;
    public bool NeedsAttention => PrintError.HasValue || Phase is PrintPhase.FilamentRunout
        or PrintPhase.AmsDisconnected or PrintPhase.FirstLayerIssue or PrintPhase.NozzleClog;
}

internal sealed class PrinterReport
{
    private JsonObject report = new();
    private PrinterSnapshot? previous;

    public PrinterSnapshot? Apply(ReadOnlySpan<byte> payload, DateTimeOffset receivedAt)
    {
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject message || message["print"] is not JsonObject print
                || Text(print, "command") is not (null or "push_status"))
                return null;

            bool newJob = Changed("subtask_id") || Changed("task_id") || Changed("subtask_name");
            bool Changed(string key) => Text(report, key) is { Length: > 0 } oldValue
                && Text(print, key) is { Length: > 0 } newValue && newValue != "0" && oldValue != newValue;

            if (Number(print, "msg") == 0 && Text(print, "gcode_state") is not null)
                report = (JsonObject)print.DeepClone();
            else
            {
                if (newJob)
                    foreach (string key in new[] { "mc_percent", "mc_remaining_time", "layer_num", "total_layer_num",
                                 "subtask_name", "gcode_file", "print_error", "hms", "stg_cur" })
                        report.Remove(key);
                Merge(report, print);
            }

            var snapshot = Snapshot(report, receivedAt, newJob ? null : previous);
            previous = snapshot;
            return snapshot;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Delta messages may update only one AMS unit or tray. Empty arrays explicitly clear the list.
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            string identity = key == "lights_report" ? "node" : "id";
            if (target[key] is JsonObject destination && value is JsonObject source)
                Merge(destination, source);
            else if (target[key] is JsonArray prior && value is JsonArray { Count: > 0 } incoming
                     && incoming.All(item => Text(item as JsonObject, identity) is not null))
            {
                foreach (var entry in incoming.OfType<JsonObject>())
                {
                    string? id = Text(entry, identity);
                    var match = prior.OfType<JsonObject>().FirstOrDefault(item => Text(item, identity) == id);
                    if (match is null) prior.Add(entry.DeepClone());
                    else Merge(match, entry);
                }
            }
            else
                target[key] = value?.DeepClone();
        }
    }

    private static PrinterSnapshot Snapshot(JsonObject print, DateTimeOffset time, PrinterSnapshot? prior)
    {
        var state = Text(print, "gcode_state") switch
        {
            "RUNNING" or "PRINTING" => PrintState.Printing,
            "PAUSE" or "PAUSED" => PrintState.Paused,
            "PREPARE" or "PREPARING" or "SLICING" => PrintState.Preparing,
            "FINISH" or "FINISHED" => PrintState.Finished,
            "FAILED" or "ERROR" => PrintState.Failed,
            "CANCELED" or "CANCELLED" => PrintState.Canceled,
            "IDLE" => PrintState.Idle,
            _ => PrintState.Unknown
        };
        var active = state is PrintState.Printing or PrintState.Preparing or PrintState.Paused;
        var run = active && (prior?.IsActive != true
            || state == PrintState.Preparing && prior.State != PrintState.Preparing)
            ? Guid.NewGuid() : prior?.RunId;
        int? remaining = active ? Bounded(print, "mc_remaining_time", 0, 100000) : null;
        DateTimeOffset? finish = null;
        if (state is PrintState.Printing or PrintState.Preparing && remaining is { } minutes)
            finish = prior?.RemainingMinutes == minutes && prior.EstimatedEnd is { } last
                ? last : time.AddMinutes(minutes);

        var device = Object(print, "device");
        var extruder = Array(Object(device, "extruder"), "info")
            .FirstOrDefault(item => Number(item, "id") == 0);
        var ams = Object(print, "ams");
        int? tray = Number(ams, "tray_now");
        int? snow = Number(extruder, "snow");
        (int? Unit, int? Slot) selected = snow is >= 0 and < 0xFFFF
            ? (snow >> 8, snow & 0xFF)
            : tray is >= 0 and < 254
                ? (tray >= 128 ? tray : tray / 4, tray >= 128 ? 0 : tray % 4)
                : (null, null);
        bool externalActive = active && (snow is >= 0xF700 and < 0xFFFF && selected.Slot != 255
            || (snow is null or 0xFFFF) && tray == 254);
        var external = Object(print, "vt_tray") ?? Array(print, "vir_slot").FirstOrDefault();
        string? wifi = Text(print, "wifi_signal");
        string? rtsp = Text(Object(print, "ipcam"), "rtsp_url");
        uint? error = uint.TryParse(Text(print, "print_error"), out var errorCode) && errorCode > 0 ? errorCode : null;
        var light = Array(print, "lights_report").FirstOrDefault(item => Text(item, "node") == "chamber_light");

        return new PrinterSnapshot
        {
            ReceivedAt = time,
            State = state,
            Job = JobName(Text(print, "subtask_name") ?? Text(print, "gcode_file")),
            RunId = run,
            Phase = active ? ReadPhase(Number(print, "stg_cur"), state) : null,
            Progress = state == PrintState.Idle ? null : Bounded(print, "mc_percent", 0, 100),
            RemainingMinutes = remaining,
            EstimatedEnd = finish,
            Layer = Bounded(print, "layer_num", 0, 100000),
            TotalLayers = Bounded(print, "total_layer_num", 1, 100000),
            Nozzle = Packed(Number(extruder, "temp"), 350) ?? Legacy(print, "nozzle_temper", "nozzle_target_temper", 350),
            Bed = Packed(Number(Object(Object(device, "bed"), "info"), "temp") ?? Number(device, "bed_temp"), 150)
                ?? Legacy(print, "bed_temper", "bed_target_temper", 150),
            Chamber = Packed(Number(Object(Object(device, "ctc"), "info"), "temp"), 120)
                ?? Legacy(print, "chamber_temper", "ctt", 120) ?? Legacy(Object(print, "info"), "temp", "ctt", 120),
            Speed = Bounded(print, "spd_lvl", 1, 4),
            CoolingFan = FanPercent(print, device),
            Wifi = wifi is not null && Regex.IsMatch(wifi, @"^-?\d{1,3}\s*dBm$") ? wifi : null,
            PrintError = error,
            AlertCount = (print["hms"] as JsonArray)?.Count ?? 0,
            CameraAvailable = rtsp is null ? null : rtsp.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase),
            LightOn = Text(light, "mode") switch { "on" => true, "off" => false, _ => null },
            Ams = ReadAms(ams, active ? selected : (null, null)),
            ExternalSpool = external is null ? null : ReadSpool(external, 0, null, externalActive, external: true)
        };
    }

    private static PrintPhase? ReadPhase(int? stage, PrintState state) => (stage, state) switch
    {
        (1, not PrintState.Paused) => PrintPhase.Leveling,
        (2, not PrintState.Paused) => PrintPhase.HeatingBed,
        (4 or 22 or 24, not PrintState.Paused) => PrintPhase.ChangingFilament,
        (7, not PrintState.Paused) => PrintPhase.HeatingNozzle,
        (8 or 19, not PrintState.Paused) => PrintPhase.CalibratingFlow,
        (10, not PrintState.Paused) => PrintPhase.InspectingFirstLayer,
        (14, not PrintState.Paused) => PrintPhase.CleaningNozzle,
        (6, PrintState.Paused) => PrintPhase.FilamentRunout,
        (26, PrintState.Paused) => PrintPhase.AmsDisconnected,
        (34, PrintState.Paused) => PrintPhase.FirstLayerIssue,
        (35, PrintState.Paused) => PrintPhase.NozzleClog,
        _ => null
    };

    private static List<AmsUnit> ReadAms(JsonObject? ams, (int? Unit, int? Slot) selected)
    {
        var units = new List<AmsUnit>();
        bool hasUnits = uint.TryParse(Text(ams, "ams_exist_bits"), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out uint unitBits);
        bool hasTrays = ulong.TryParse(Text(ams, "tray_exist_bits"), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out ulong trayBits);

        foreach (var unit in Array(ams, "ams"))
        {
            if (Bounded(unit, "id", 0, 239) is not { } id
                || hasUnits && id < 16 && (unitBits & (1u << id)) == 0)
                continue;

            var spools = new List<Spool>();
            foreach (var slot in Array(unit, "tray"))
            {
                if (Bounded(slot, "id", 0, 3) is not { } index)
                    continue;

                int bit = id * 4 + index;
                bool? loaded = hasTrays && bit < 64 ? (trayBits & (1UL << bit)) != 0 : null;
                spools.Add(ReadSpool(slot, index, loaded, id == selected.Unit && index == selected.Slot));
            }

            double? temperature = Decimal(unit, "temp");
            units.Add(new AmsUnit(id, Bounded(unit, "humidity_raw", 1, 100),
                Bounded(unit, "humidity", 1, 5) is { } level ? 6 - level : null,
                temperature is > 0 and <= 100 ? temperature : null,
                Bounded(unit, "dry_time", 1, 1440), spools.OrderBy(spool => spool.Slot).ToArray()));
        }
        return units.OrderBy(unit => unit.Id).ToList();
    }

    private static Spool ReadSpool(JsonObject item, int slot, bool? reportedLoaded, bool active, bool external = false)
    {
        var material = Text(item, "tray_type") ?? "";
        var color = Text(item, "tray_color");
        var usableColor = color is not null && Regex.IsMatch(color, @"^[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$")
            ? color[..6] : null;
        bool loaded = reportedLoaded ?? material.Length > 0;
        return new Spool(slot, material, Text(item, "tray_sub_brands"), usableColor,
            loaded && !external ? Bounded(item, "remain", 0, 100) : null, loaded, active && loaded);
    }

    private static int? FanPercent(JsonObject print, JsonObject? device)
    {
        var part = Array(Object(device, "airduct"), "parts")
            .FirstOrDefault(item => Number(item, "id") is { } id && ((id >> 4) & 0xff) == 1);
        if (Bounded(part, "spd", 0, 100) is { } speed) return speed;
        return Bounded(print, "cooling_fan_speed", 0, 15) is { } raw ? (int)Math.Round(raw * 100.0 / 15) : null;
    }

    private static Temperature? Packed(int? packed, int max)
    {
        if (packed is not > 0) return null;
        int current = packed.Value & 0xffff;
        int target = (packed.Value >> 16) & 0xffff;
        return current > 0 && current <= max ? new Temperature(current, target is > 0 && target <= max ? target : null) : null;
    }

    private static Temperature? Legacy(JsonObject? value, string currentKey, string targetKey, int max)
    {
        double? current = Decimal(value, currentKey);
        double? target = Decimal(value, targetKey);
        return current is > 0 && current <= max ? new Temperature(current.Value, target is > 0 && target <= max ? target : null) : null;
    }

    private static string? JobName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string file = name.Replace('\\', '/').Split('/')[^1];
        foreach (string suffix in new[] { ".gcode.3mf", ".3mf", ".gcode" })
            if (file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return file[..^suffix.Length];
        return file;
    }

    private static JsonObject? Object(JsonObject? node, string key) => node?[key] as JsonObject;
    private static IEnumerable<JsonObject> Array(JsonObject? node, string key) =>
        node?[key] is JsonArray items ? items.OfType<JsonObject>() : [];
    private static string? Text(JsonObject? node, string key) => node?[key] is JsonValue value ? value.ToString() : null;
    private static int? Number(JsonObject? node, string key) =>
        int.TryParse(Text(node, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
    private static int? Bounded(JsonObject? node, string key, int min, int max) =>
        Number(node, key) is { } value && value >= min && value <= max ? value : null;
    private static double? Decimal(JsonObject? node, string key) =>
        double.TryParse(Text(node, key), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;
}
