using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace P2SMonitor.Localization;

public sealed class Localizer : INotifyPropertyChanged
{
    private static readonly ResourceManager Resources = new("P2SMonitor.Localization.Strings", typeof(Localizer).Assembly);
    private static readonly string PreferencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "P2SMonitor", "language");

    public static Localizer Current { get; } = new();

    public CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");
    public string LanguageCode => Culture.TwoLetterISOLanguageName;
    public XmlLanguage XmlLanguage => XmlLanguage.GetLanguage(Culture.IetfLanguageTag);
    public string this[string key] => Resources.GetString(key, Culture) ?? key;
    public string Format(string key, params object?[] values) => string.Format(Culture, this[key], values);

    public event PropertyChangedEventHandler? PropertyChanged;

    private Localizer() { }

    internal void LoadPreference()
    {
        string? stored = null;
        try { stored = File.ReadAllText(PreferencePath).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Select(stored, remember: false);
    }

    internal void Select(string? language, bool remember)
    {
        var culture = CultureInfo.GetCultureInfo(language == "fr" ? "fr-FR" : "en-US");
        if (remember) SavePreference(culture.TwoLetterISOLanguageName);
        if (Culture.Equals(culture)) return;

        Culture = culture;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(XmlLanguage)));
    }

    private static void SavePreference(string language)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
            string staged = $"{PreferencePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(staged, language);
                File.Move(staged, PreferencePath, overwrite: true);
            }
            finally { File.Delete(staged); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
