using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Serilog;

namespace NyxRepair.Core.Sources;

public sealed record UupBuild(string Id, string Title, string Build, string Arch, DateTimeOffset? Created);

public sealed record UupFile(string Name, string Url, string? Sha1, long Size);

public sealed record UupFileSet(string UpdateName, IReadOnlyList<UupFile> Files)
{
    /// <summary>The update packages (.msu) in the set: the checkpoint and the cumulative update.</summary>
    public IReadOnlyList<UupFile> UpdatePackages =>
        Files.Where(f => f.Name.EndsWith(".msu", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed record DownloadProgress(string File, long Received, long Total);

/// <summary>
/// Talks to the UUP dump API, which lists the files Microsoft's update servers hand out for a
/// build, with direct download links. Links expire, so they are always fetched fresh.
/// </summary>
public sealed class UupDumpClient
{
    private const string ApiBase = "https://api.uupdump.net/";

    private static readonly HttpClient Api = CreateClient(TimeSpan.FromMinutes(2));

    // Downloads are gigabytes; the cancellation token is what ends them, not a timeout.
    private static readonly HttpClient Downloads = CreateClient(Timeout.InfiniteTimeSpan);

    private readonly ILogger _log;

    public UupDumpClient(ILogger log)
    {
        _log = log.ForContext<UupDumpClient>();
    }

    public async Task<IReadOnlyList<UupBuild>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var url = $"{ApiBase}listid.php?search={Uri.EscapeDataString(query)}&sortByDate=1";
        using var document = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        var response = document.RootElement.GetProperty("response");
        ThrowIfError(response);

        var builds = new List<UupBuild>();
        if (!response.TryGetProperty("builds", out var list))
        {
            return builds;
        }

        // The API returns the list as an array or as an object keyed by position.
        IEnumerable<JsonElement> items = list.ValueKind switch
        {
            JsonValueKind.Array => list.EnumerateArray().ToList(),
            JsonValueKind.Object => list.EnumerateObject().Select(p => p.Value).ToList(),
            _ => [],
        };

        foreach (var item in items)
        {
            var id = Text(item, "uuid");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            DateTimeOffset? created = null;
            if (item.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var seconds))
            {
                created = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }

            builds.Add(new UupBuild(id, Text(item, "title"), Text(item, "build"), Text(item, "arch"), created));
        }

        return builds;
    }

    public async Task<UupFileSet> GetFilesAsync(string id, string language, string edition, CancellationToken cancellationToken)
    {
        // The update packages are the same for every language and edition; these only keep
        // the answer small.
        var url = $"{ApiBase}get.php?id={Uri.EscapeDataString(id)}&lang={Uri.EscapeDataString(language)}&edition={Uri.EscapeDataString(edition)}";
        using var document = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        var response = document.RootElement.GetProperty("response");
        ThrowIfError(response);

        var files = new List<UupFile>();
        if (response.TryGetProperty("files", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in map.EnumerateObject())
            {
                var value = property.Value;
                long size = 0;
                if (value.TryGetProperty("size", out var s))
                {
                    if (s.ValueKind == JsonValueKind.Number)
                    {
                        s.TryGetInt64(out size);
                    }
                    else if (s.ValueKind == JsonValueKind.String)
                    {
                        long.TryParse(s.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                    }
                }

                var sha1 = Text(value, "sha1");
                files.Add(new UupFile(property.Name, Text(value, "url"), string.IsNullOrEmpty(sha1) ? null : sha1, size));
            }
        }

        return new UupFileSet(Text(response, "updateName"), files);
    }

    /// <summary>
    /// Downloads one file, continuing a partial download, and checks size and SHA-1. A file
    /// that fails the check is deleted, because resuming it would never fix it.
    /// </summary>
    public async Task DownloadAsync(UupFile file, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var have = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        if (have == file.Size && file.Size > 0 && await VerifyAsync(destination, file, cancellationToken).ConfigureAwait(false))
        {
            _log.Information("{File} is already downloaded and verified", file.Name);
            return;
        }

        // A file at least as large as expected can't be a partial download of this one.
        if (have >= file.Size)
        {
            File.Delete(destination);
            have = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (have > 0)
        {
            request.Headers.Range = new RangeHeaderValue(have, null);
        }

        using var response = await Downloads.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // A server that ignores the range sends the whole file again.
        var append = have > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!append)
        {
            have = 0;
        }

        await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var output = new FileStream(destination, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            var buffer = new byte[1 << 20];
            var lastReport = DateTime.MinValue;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                have += read;
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 250)
                {
                    lastReport = DateTime.UtcNow;
                    progress?.Report(new DownloadProgress(file.Name, have, file.Size));
                }
            }
        }

        progress?.Report(new DownloadProgress(file.Name, have, file.Size));
        if (!await VerifyAsync(destination, file, cancellationToken).ConfigureAwait(false))
        {
            File.Delete(destination);
            throw new InvalidDataException($"{file.Name} didn't match the size or SHA-1 UUP dump lists and was deleted. Download it again.");
        }

        _log.Success("{File} downloaded and verified", file.Name);
    }

    public static async Task<bool> VerifyAsync(string path, UupFile file, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != file.Size)
        {
            return false;
        }

        if (file.Sha1 is null)
        {
            return true;
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), file.Sha1, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NyxRepair", "1.0"));
        return client;
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await Api.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static void ThrowIfError(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
        {
            throw new InvalidOperationException($"UUP dump: {error.GetString()}");
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
