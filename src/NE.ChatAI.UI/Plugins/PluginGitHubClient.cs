using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NE.ChatAI.Plugins;

internal sealed record GitHubReleaseInfo(string TagName, Uri? ZipAssetUrl, Uri? ManifestAssetUrl);

internal sealed class PluginGitHubClient(IHttpClientFactory httpClients)
{
    public async Task<(GitHubReleaseInfo? Release, PluginErrorKind Error, string? Detail)> FetchLatestReleaseAsync(string repository, CancellationToken cancellationToken)
    {
        HttpClient client = CreateGitHubClient();
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri($"repos/{repository}/releases/latest", UriKind.Relative), timeoutCts.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return await FetchFirstNonDraftReleaseAsync(client, repository, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return (null, PluginErrorKind.NetworkFailed, $"HTTP {(int)response.StatusCode}");

            Stream body = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);

            await using (body.ConfigureAwait(false))
            {
                using JsonDocument doc = await JsonDocument.ParseAsync(body, cancellationToken: timeoutCts.Token).ConfigureAwait(false);

                return ParseReleaseElement(doc.RootElement);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, PluginErrorKind.NetworkFailed, exception.Message);
        }
    }

    private HttpClient CreateGitHubClient()
    {
        HttpClient client = httpClients.CreateClient(PluginManager.HttpClientName);
        client.BaseAddress ??= new Uri("https://api.github.com/");

        if (client.DefaultRequestHeaders.UserAgent.Count == 0)
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NE.ChatAI/1.0");

        if (client.DefaultRequestHeaders.Accept.Count == 0)
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        return client;
    }

    private static async Task<(GitHubReleaseInfo? Release, PluginErrorKind Error, string? Detail)> FetchFirstNonDraftReleaseAsync(HttpClient client, string repository, CancellationToken cancellationToken)
    {
        using HttpResponseMessage listResponse = await client.GetAsync(new Uri($"repos/{repository}/releases?per_page=6", UriKind.Relative), cancellationToken).ConfigureAwait(false);

        if (listResponse.StatusCode == HttpStatusCode.NotFound)
            return (null, PluginErrorKind.ReleaseNotFound, repository);

        if (!listResponse.IsSuccessStatusCode)
            return (null, PluginErrorKind.NetworkFailed, $"HTTP {(int)listResponse.StatusCode}");

        Stream body = await listResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (body.ConfigureAwait(false))
        {
            using JsonDocument doc = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("draft", out JsonElement draftProp) && draftProp.ValueKind == JsonValueKind.True)
                        continue;

                    return ParseReleaseElement(item);
                }
            }
        }

        return (null, PluginErrorKind.ReleaseNotFound, repository);
    }

    private static (GitHubReleaseInfo? Release, PluginErrorKind Error, string? Detail) ParseReleaseElement(JsonElement release)
    {
        var tagName = release.TryGetProperty("tag_name", out JsonElement tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? tagProp.GetString() ?? string.Empty
            : string.Empty;

        Uri? zipUrl = null;
        Uri? manifestUrl = null;

        if (release.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out JsonElement nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString()
                    : null;
                var urlText = asset.TryGetProperty("browser_download_url", out JsonElement urlProp) && urlProp.ValueKind == JsonValueKind.String
                    ? urlProp.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(name) || !Uri.TryCreate(urlText, UriKind.Absolute, out Uri? assetUri))
                    continue;

                if (name.Equals(PluginManager.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                    manifestUrl = assetUri;
                else if (zipUrl is null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    zipUrl = assetUri;
            }
        }

        return (new GitHubReleaseInfo(tagName, zipUrl, manifestUrl), PluginErrorKind.None, null);
    }

    public async Task<(byte[]? Bytes, PluginErrorKind Error, string? Detail)> DownloadBytesAsync(Uri url, long maxBytes, CancellationToken cancellationToken)
    {
        HttpClient client = CreateGitHubClient();
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

        try
        {
            using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return (null, PluginErrorKind.NetworkFailed, $"HTTP {(int)response.StatusCode}");

            if (response.Content.Headers.ContentLength is long length && length > maxBytes)
                return (null, PluginErrorKind.ManifestInvalid, $"Plugin download exceeds the {FormatLimit(maxBytes)} limit.");

            Stream stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);

            await using (stream.ConfigureAwait(false))
            {
                using MemoryStream buffer = new();
                var chunk = new byte[16384];
                long total = 0;

                while (true)
                {
                    var read = await stream.ReadAsync(chunk, timeoutCts.Token).ConfigureAwait(false);

                    if (read == 0)
                        break;

                    total += read;

                    if (total > maxBytes)
                        return (null, PluginErrorKind.ManifestInvalid, $"Plugin download exceeds the {FormatLimit(maxBytes)} limit.");

                    await buffer.WriteAsync(chunk.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                }

                return (buffer.ToArray(), PluginErrorKind.None, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, PluginErrorKind.NetworkFailed, exception.Message);
        }
    }

    private static string FormatLimit(long maxBytes)
        => maxBytes >= 1024 * 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{maxBytes / (1024 * 1024)} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{maxBytes / 1024} KB");
}
