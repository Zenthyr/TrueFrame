using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrueFrame.Services;

public sealed record ReleaseAsset(string Name, Uri Url, long Size);

/// <summary>Notes is untrusted text from the release page, cleaned and length-capped. Show it as plain text.</summary>
public sealed record ReleaseInfo(
    Version Version, string Tag, string Notes, Uri Page, IReadOnlyList<ReleaseAsset> Assets);

public enum UpdateStatus { UpToDate, Available, NotConfigured, Offline, RateLimited, NotFound, BadResponse }

/// <summary>Newer is newest first and holds every release above the running version.</summary>
public sealed record UpdateResult(UpdateStatus Status, IReadOnlyList<ReleaseInfo> Newer)
{
    public ReleaseInfo? Latest => Newer.Count > 0 ? Newer[0] : null;
}

/// <summary>Manual update check against GitHub Releases. Sends one GET, only when CheckAsync is called.
/// Pre-releases count, because TrueFrame publishes every release as one. Downloads nothing else.</summary>
public sealed class UpdateCheckService(HttpMessageHandler? handler = null)
{
    private const int MaxResponseBytes = 5 * 1024 * 1024;
    private const int MaxNotes = 4000;

    public async Task<UpdateResult> CheckAsync(
        string? repository, Version current, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!IsRepository(repository)) return Only(UpdateStatus.NotConfigured);

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(20);
        client.MaxResponseContentBufferSize = MaxResponseBytes;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{repository}/releases?per_page=100");
        request.Headers.UserAgent.ParseAdd("TrueFrame-update-check"); // GitHub rejects requests without one
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        try
        {
            using var response = await client.SendAsync(request, cancel).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return Only(UpdateStatus.RateLimited);
            if (response.StatusCode == HttpStatusCode.NotFound) return Only(UpdateStatus.NotFound);
            if (!response.IsSuccessStatusCode) return Only(UpdateStatus.BadResponse);
            var json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            return Parse(json, current);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return Only(UpdateStatus.Offline); // timed out
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Only(UpdateStatus.Offline);
        }
    }

    public static UpdateResult Parse(string json, Version current)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return Only(UpdateStatus.BadResponse);
            var running = Three(current);
            var newer = new List<ReleaseInfo>();
            var readable = 0;
            var total = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return Only(UpdateStatus.BadResponse);
                if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                total++;
                var tag = Text(item, "tag_name");
                if (!TryVersion(tag, out var version) || Link(item, "html_url") is not { } page) continue;
                readable++;
                if (version <= running) continue;
                newer.Add(new ReleaseInfo(version, tag, Clean(Text(item, "body")), page, Assets(item)));
            }
            // Releases exist but none can be read: do not claim the user is up to date.
            if (total > 0 && readable == 0) return Only(UpdateStatus.BadResponse);
            if (newer.Count == 0) return Only(UpdateStatus.UpToDate);
            return new UpdateResult(UpdateStatus.Available,
                newer.OrderByDescending(r => r.Version).ToList());
        }
        catch (JsonException)
        {
            return Only(UpdateStatus.BadResponse);
        }
    }

    private static UpdateResult Only(UpdateStatus status) => new(status, []);

    private static bool IsRepository(string? value) =>
        value is not null &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant) &&
        value.Split('/')[1] is not ("." or "..");

    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static bool TryVersion(string tag, out Version version)
    {
        var match = Regex.Match(tag, @"\Av?(\d{1,6}\.\d{1,6}\.\d{1,6})\z", RegexOptions.CultureInvariant);
        version = match.Success && Version.TryParse(match.Groups[1].Value, out var parsed) ? parsed : new Version();
        return match.Success;
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "";

    // Only https links on github.com are kept, so a changed response cannot point somewhere else.
    private static Uri? Link(JsonElement item, string name) =>
        Uri.TryCreate(Text(item, name), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? uri : null;

    private static IReadOnlyList<ReleaseAsset> Assets(JsonElement release)
    {
        var assets = new List<ReleaseAsset>();
        if (!release.TryGetProperty("assets", out var list) || list.ValueKind != JsonValueKind.Array)
            return assets;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = Text(item, "name");
            // The name becomes a file name later, so it must not be a path.
            if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0) continue;
            if (Link(item, "browser_download_url") is not { } url) continue;
            if (!item.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var bytes) || bytes < 0) continue;
            assets.Add(new ReleaseAsset(name, url, bytes));
        }
        return assets;
    }

    private static string Clean(string text)
    {
        var kept = new string(text.Where(c => c is '\n' or '\t' ||
            (!char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).ToArray()).Trim();
        return kept.Length <= MaxNotes ? kept : kept[..MaxNotes] + "\u2026";
    }
}
