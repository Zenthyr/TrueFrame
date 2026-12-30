using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace TrueFrame.Services;

public enum DownloadStatus { Verified, NoChecksum, Mismatch, FileExists, Offline, WriteFailed }

/// <summary>Path is set only when Status is Verified.</summary>
public sealed record DownloadResult(DownloadStatus Status, string? Path = null);

/// <summary>Downloads one release file on request and keeps it only if its size and SHA-256 match
/// release_manifest.json. Never runs or installs it. The hash comes from the same release, so it catches a
/// damaged or swapped download, not a compromised GitHub account.</summary>
public sealed class UpdateDownloadService(HttpMessageHandler? handler = null, TimeSpan? stall = null)
{
    public const string ManifestName = "release_manifest.json";
    private const int MaxManifestBytes = 1024 * 1024;
    private const long MaxFileBytes = 500L * 1024 * 1024;
    private readonly TimeSpan _stall = stall ?? TimeSpan.FromSeconds(30);

    /// <summary>Portable copies take the zip; installed copies take the installer when there is one.</summary>
    public static ReleaseAsset? Choose(ReleaseInfo release, bool portable)
    {
        ArgumentNullException.ThrowIfNull(release);
        ReleaseAsset? With(string extension) => release.Assets.FirstOrDefault(a =>
            a.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        return portable ? With(".zip") : With(".exe") ?? With(".zip");
    }

    /// <summary>A cancelled download throws OperationCanceledException and leaves no partial file.
    /// An existing file with other content is never overwritten.</summary>
    public async Task<DownloadResult> DownloadAsync(ReleaseInfo release, ReleaseAsset asset, string folder,
        IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (asset.Name != Path.GetFileName(asset.Name) || asset.Name is "" or "." or "..")
            return new(DownloadStatus.NoChecksum);
        var manifest = release.Assets.FirstOrDefault(a => a.Name == ManifestName);
        if (manifest is null) return new(DownloadStatus.NoChecksum);

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(30); // until the headers arrive; reads have their own limit
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TrueFrame-update-check");

        var final = Path.Combine(folder, asset.Name);
        string? part = null;
        try
        {
            var json = new MemoryStream();
            if (!await CopyAsync(client, manifest.Url, json, MaxManifestBytes, null, null, cancel)
                    .ConfigureAwait(false))
                return new(DownloadStatus.NoChecksum);
            if (Expected(json.ToArray(), release.Tag, asset.Name) is not var (hash, size) ||
                size != asset.Size || size > MaxFileBytes)
                return new(DownloadStatus.NoChecksum);

            if (File.Exists(final))
            {
                await using var old = File.OpenRead(final);
                var same = Convert.ToHexString(await SHA256.HashDataAsync(old, cancel).ConfigureAwait(false))
                    .Equals(hash, StringComparison.OrdinalIgnoreCase);
                return same ? new(DownloadStatus.Verified, final) : new(DownloadStatus.FileExists);
            }

            Directory.CreateDirectory(folder);
            // A random name: nothing that already exists is opened or deleted.
            var temporary = final + "." + Path.GetRandomFileName() + ".part";
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                part = temporary;
                if (!await CopyAsync(client, asset.Url, file, size, sha, progress, cancel).ConfigureAwait(false) ||
                    file.Length != size)
                    return new(DownloadStatus.Mismatch);
            }
            if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase))
                return new(DownloadStatus.Mismatch);

            File.Move(part, final); // fails rather than replaces
            part = null;
            MarkAsDownloaded(final);
            return new(DownloadStatus.Verified, final);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new(DownloadStatus.Offline); // timed out or stalled
        }
        catch (HttpRequestException)
        {
            return new(DownloadStatus.Offline);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(ex is HttpIOException ? DownloadStatus.Offline : DownloadStatus.WriteFailed);
        }
        finally
        {
            if (part is not null)
            {
                try { File.Delete(part); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine("Partial download not deleted: " + ex.Message);
                }
            }
        }
    }

    /// <summary>False when the server sends more than limit bytes.</summary>
    private async Task<bool> CopyAsync(HttpClient client, Uri url, Stream target, long limit,
        IncrementalHash? sha, IProgress<double>? progress, CancellationToken cancel)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        idle.CancelAfter(_stall);
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit) return false;
            sha?.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            progress?.Report((double)total / limit);
            idle.CancelAfter(_stall);
        }
        return true;
    }

    private static (string Hash, long Size)? Expected(byte[] json, string tag, string name)
    {
        try
        {
            ReadOnlyMemory<byte> bytes = json;
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "app") != "TrueFrame" ||
                Text(root, "tag") != tag ||
                !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var item in assets.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Text(item, "name") != name) continue;
                var hash = Text(item, "sha256");
                return hash.Length == 64 && hash.All(char.IsAsciiHexDigit) &&
                    item.TryGetProperty("sizeBytes", out var size) && size.ValueKind == JsonValueKind.Number &&
                    size.TryGetInt64(out var length) && length > 0
                        ? (hash, length) : null;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string Text(JsonElement item, string property) =>
            item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : "";
    }

    // Keeps the Windows "downloaded from the internet" warning, which HttpClient does not add by itself.
    private static void MarkAsDownloaded(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine("Download not marked (not NTFS?): " + ex.Message);
        }
    }
}
