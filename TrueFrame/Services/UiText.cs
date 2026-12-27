using System.IO;
using System.Reflection;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Looks up UI strings. en-US is the base; another language overrides the keys it has.</summary>
public sealed class UiText
{
    private readonly Dictionary<string, string> _strings;

    private UiText(Dictionary<string, string> strings) => _strings = strings;

    public string this[string key] => _strings.TryGetValue(key, out var value) ? value : key;

    public static UiText Load(string language = "en-US")
    {
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        Merge(strings, "en-US");
        if (language == "vi-VN") Merge(strings, "vi-VN");
        return new UiText(strings);
    }

    private static void Merge(Dictionary<string, string> strings, string language)
    {
        try
        {
            // Embedded, so a single-file build needs no Localization folder.
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("Localization." + language + ".json")
                ?? throw new FileNotFoundException("UI strings are missing from the build.");
            using var document = JsonDocument.Parse(stream);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String)
                    strings[property.Name] = property.Value.GetString()!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("UI strings not loaded (" + language + "): " + ex.Message);
        }
    }
}
