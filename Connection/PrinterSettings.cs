using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace P2SMonitor.Connection;

internal sealed class PrinterSettings(IPAddress address, string serial, string accessCode, bool rememberCode = false,
    bool allowControl = true)
{
    public IPAddress Address { get; } = address;
    public string Serial { get; } = serial;
    public string AccessCode { get; } = accessCode;
    public bool RememberCode { get; } = rememberCode;
    public bool AllowControl { get; } = allowControl;

    public static bool TryParseAddress(string text, out IPAddress? address)
    {
        address = null;
        if (!IPAddress.TryParse(text.Trim(), out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork
            || parsed.ToString() != text.Trim())
            return false;

        var subnet = parsed.GetAddressBytes();
        if (subnet[0] != 10 && !(subnet[0] == 172 && subnet[1] is >= 16 and <= 31)
            && !(subnet[0] == 192 && subnet[1] == 168))
            return false;

        address = parsed;
        return true;
    }

    public static bool IsSerial(string? text) => text is not null && Regex.IsMatch(text, @"^22E[A-Z0-9]{10,18}$");

    public static bool IsAccessCode(string text) => Regex.IsMatch(text, @"^[A-Za-z0-9]{8}$");
}

internal static class StudioProfile
{
    private static readonly string PathToProfile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BambuStudio", "BambuStudio.conf");

    public static string? SelectedSerial() => Read(serial: null).Serial;

    public static string? AccessCodeFor(string serial) => Read(serial).Code;

    private static (string? Serial, string? Code) Read(string? serial)
    {
        try
        {
            // Studio may append a checksum after the document while keeping the main content in JSON.
            byte[] data = File.ReadAllBytes(PathToProfile);
            var reader = new Utf8JsonReader(data.AsSpan().StartsWith("\uFEFF"u8) ? data.AsSpan(3) : data);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (serial is null && root.TryGetProperty("app", out var app)
                && app.TryGetProperty("user_last_selected_machine", out var selected))
                serial = selected.GetString();

            if (serial is null || !PrinterSettings.IsSerial(serial))
                return (null, null);

            foreach (string key in new[] { "user_access_code", "access_code" })
            {
                if (root.TryGetProperty(key, out var codes) && codes.ValueKind == JsonValueKind.Object
                    && codes.TryGetProperty(serial, out var code) && code.ValueKind == JsonValueKind.String
                    && code.GetString() is { } value && PrinterSettings.IsAccessCode(value))
                    return (serial, value);
            }

            return (serial, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return (null, null);
        }
    }
}

internal sealed record PrinterPreferences(string Address, string Serial, string? ProtectedCode = null)
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "P2SMonitor", "printer.json");

    public static PrinterPreferences? Load()
    {
        try { return JsonSerializer.Deserialize<PrinterPreferences>(File.ReadAllText(SettingsPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public string? GetRememberedCode()
    {
        if (string.IsNullOrWhiteSpace(ProtectedCode) || !PrinterSettings.IsSerial(Serial))
            return null;

        byte[]? plain = null;
        try
        {
            plain = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedCode),
                Encoding.ASCII.GetBytes(Serial), DataProtectionScope.CurrentUser);
            var code = Encoding.ASCII.GetString(plain);
            return PrinterSettings.IsAccessCode(code) ? code : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void Save(PrinterSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string staged = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var preferences = new PrinterPreferences(settings.Address.ToString(), settings.Serial,
                    settings.RememberCode ? ProtectCode(settings) : null);
                File.WriteAllText(staged, JsonSerializer.Serialize(preferences));
                File.Move(staged, SettingsPath, overwrite: true);
            }
            finally { File.Delete(staged); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string? ProtectCode(PrinterSettings settings)
    {
        var plain = Encoding.ASCII.GetBytes(settings.AccessCode);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(plain,
                Encoding.ASCII.GetBytes(settings.Serial), DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
