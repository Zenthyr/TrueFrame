using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record TrueFrameDocument
{
    public required string Format { get; init; }
    public required int Version { get; init; }
    public string AppVersion { get; init; } = "";
    public required List<string> Tweaks { get; init; }
    public required List<GameProfile> GameProfiles { get; init; }
    public string Checksum { get; init; } = "";
}

/// <summary>
/// The .trueframe format: tweak ids and game profiles, no registry values, so a file can only select what the
/// built-in catalog already does. The checksum finds damage or hand edits; it is not a signature.
/// </summary>
public static class TrueFrameFile
{
    public const int MaxBytes = 256 * 1024;
    private const string FormatName = "trueframe";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>Leaves out paths, the user name and the machine name.</summary>
    public static string Write(IEnumerable<string> tweakIds, IEnumerable<GameProfile> profiles, string appVersion,
        params string[] secrets)
    {
        bool Private(string value) => value.IndexOfAny(['\\', '/']) >= 0
            || secrets.Any(s => s.Length > 1 && value.Contains(s, StringComparison.OrdinalIgnoreCase));
        var document = new TrueFrameDocument
        {
            Format = FormatName,
            Version = 1,
            AppVersion = appVersion,
            Tweaks = tweakIds.Distinct().Order(StringComparer.Ordinal).ToList(),
            GameProfiles = profiles.Where(p => !Private(p.ProcessName))
                .Select(p => Private(p.DisplayName) ? p with { DisplayName = "" } : p).ToList(),
        };
        return JsonSerializer.Serialize(document with { Checksum = Hash(document) }, Json);
    }

    /// <summary>Throws InvalidDataException for anything that is not exactly this format.</summary>
    public static TrueFrameDocument Read(string content)
    {
        if (content.Length > MaxBytes) throw new InvalidDataException("The file is too large.");
        TrueFrameDocument? document;
        try { document = JsonSerializer.Deserialize<TrueFrameDocument>(content, Json); }
        catch (JsonException ex) { throw new InvalidDataException("Not a valid .trueframe file: " + ex.Message); }
        if (document is not { Format: FormatName, Version: 1 })
            throw new InvalidDataException("Unknown file format or version.");
        if (document.Tweaks is null || document.GameProfiles is null || document.Tweaks.Count > 500
            || document.GameProfiles.Count > 200
            || document.Tweaks.Any(t => string.IsNullOrEmpty(t) || t.Length > 64)
            || document.GameProfiles.Any(p => p?.ProcessName is null || p.DisplayName is null
                || p.BackgroundRules is null || p.BackgroundRules.Any(r => r is null)))
            throw new InvalidDataException("The file has missing or oversized entries.");
        if (Hash(document with { Checksum = "" }) != document.Checksum)
            throw new InvalidDataException("The checksum does not match; the file was changed or damaged.");
        return document;
    }

    private static string Hash(TrueFrameDocument document) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(document with { Checksum = "" }, Json)));
}
