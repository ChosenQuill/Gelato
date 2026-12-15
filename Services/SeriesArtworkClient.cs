using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Drawing;

namespace Gelato.Services;

/// <summary>Public series artwork looked up by an exact external identifier.</summary>
public sealed class SeriesArtworkClient(HttpClient http, IImageProcessor images)
{
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal sealed record Artwork(byte[] Bytes, string MimeType);
    private sealed record MazeImage(string? Original);
    private sealed record ExternalIds(string? Imdb, long? Thetvdb);
    private sealed record MazeShow(ExternalIds? Externals, MazeImage? Image);
    private sealed record SuggestionImage(string? ImageUrl);
    private sealed record Suggestion(string? Id, string? Qid, SuggestionImage? I);
    private sealed record Suggestions(Suggestion[]? D);
    internal sealed class RateLimitedException : Exception;

    internal static bool IsImdb(string? value) =>
        value is not null && Regex.IsMatch(value, @"\Att[0-9]{7,12}\z", RegexOptions.CultureInvariant);

    private static bool OnHost(Uri uri, string host) =>
        uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo == ""
        && uri.IdnHost == host && uri.Fragment == "" && uri.Query == "";

    // Unknown or signed addon URLs stay with the existing on-demand loader. Only these public
    // poster templates can be checked ahead of first access, without forwarding any sidecar data.
    internal async Task<bool> IsBrokenLazyAsync(string source, string imdb, bool knownDead, CancellationToken ct)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)
            || !(OnHost(uri, "live.metahub.space") || OnHost(uri, "images.metahub.space"))
            || uri.AbsolutePath != $"/poster/small/{imdb}/img")
            return knownDead;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (uri.IdnHost == "images.metahub.space"
            && res.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
            && res.Headers.Location is { } target && OnHost(target, "live.metahub.space")
            && target.AbsolutePath == uri.AbsolutePath)
        {
            using var live = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return IsMissingPoster(live);
        }
        return IsMissingPoster(res);
    }

    private static bool IsMissingPoster(HttpResponseMessage res)
    {
        CheckRateLimit(res);
        if (!res.IsSuccessStatusCode)
            return res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;

        // Do not download or replace a healthy lazy poster. An ambiguous response (such
        // as a redirect, a transient outage or another image format) stays with Gelato.
        return res.Content.Headers.ContentLength == 0
            || res.Content.Headers.ContentType?.MediaType is "text/html" or "application/json";
    }

    internal async Task<Artwork?> FindAsync(string imdb, string? tvdb, CancellationToken ct)
    {
        if (!IsImdb(imdb))
            return null;

        try
        {
            var maze = await ReadJson<MazeShow>(new Uri($"https://api.tvmaze.com/lookup/shows?imdb={imdb}"), true, ct);
            if (maze?.Externals?.Imdb == imdb
                && (string.IsNullOrEmpty(tvdb) || maze.Externals.Thetvdb is null || maze.Externals.Thetvdb.ToString() == tvdb)
                && await GetImage(maze.Image?.Original, "static.tvmaze.com", ct) is { } poster)
                return poster;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // The public sources are independent. A slow or oversized first response still
            // leaves the exact IMDb lookup available.
        }

        return await GetSuggestionImage(imdb, episode: false, ct);
    }

    internal Task<Artwork?> FindEpisodeAsync(string imdb, CancellationToken ct) =>
        IsImdb(imdb) ? GetSuggestionImage(imdb, episode: true, ct) : Task.FromResult<Artwork?>(null);

    private async Task<Artwork?> GetSuggestionImage(string imdb, bool episode, CancellationToken ct)
    {
        var suggestions = await ReadJson<Suggestions>(
            new Uri($"https://v3.sg.media-imdb.com/suggestion/t/{imdb}.json"), false, ct);
        var match = suggestions?.D?.FirstOrDefault(row =>
            row?.Id == imdb && (episode ? row.Qid == "tvEpisode" : row.Qid is "tvSeries" or "tvMiniSeries"));
        return await GetImage(match?.I?.ImageUrl, "m.media-amazon.com", ct);
    }

    private async Task<T?> ReadJson<T>(Uri url, bool mazeLookup, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        CheckRateLimit(response);
        if (mazeLookup && response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            && response.Headers.Location is { } location && Uri.TryCreate(url, location, out var target)
            && OnHost(target, "api.tvmaze.com") && Regex.IsMatch(target.AbsolutePath, @"\A/shows/[0-9]+\z"))
            return await ReadJson<T>(target, false, timeout.Token);

        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
            return default;

        try
        {
            await response.Content.LoadIntoBufferAsync(512 * 1024, timeout.Token);
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsByteArrayAsync(timeout.Token), Json);
        }
        catch (JsonException) { return default; }
    }

    private static void CheckRateLimit(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RateLimitedException();
    }

    private static bool IsImageType(string? mime) => mime is "image/jpeg" or "image/png";

    private async Task<Artwork?> GetImage(string? source, string host, CancellationToken ct)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || !OnHost(uri, host))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        CheckRateLimit(response);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || !IsImageType(mime) || response.Content.Headers.ContentLength > MaxImageBytes)
            return null;

        return await DecodeAsync(response.Content, mime!, timeout.Token);
    }

    private async Task<Artwork?> DecodeAsync(HttpContent content, string mime, CancellationToken ct)
    {
        await content.LoadIntoBufferAsync(MaxImageBytes, ct);
        var bytes = await content.ReadAsByteArrayAsync(ct);
        if (mime == "image/jpeg" ? !IsJpeg(bytes) : !IsPng(bytes))
            return null;

        // The dimension probe bounds the decode. Generating a blurhash exercises Jellyfin's
        // pixel decoder too, so a plausible header alone cannot get a corrupt poster installed.
        var extension = mime == "image/jpeg" ? ".jpg" : ".png";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + extension);
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync(bytes, ct);
            var size = images.GetImageDimensions(path);
            if (size.Width < 48 || size.Height < 48 || (long)size.Width * size.Height > 24_000_000
                || string.IsNullOrWhiteSpace(images.GetImageBlurHash(path, size)))
                return null;
            return new Artwork(bytes, mime);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static bool IsJpeg(byte[] bytes) =>
        bytes is [0xff, 0xd8, 0xff, .., 0xff, 0xd9];

    private static bool IsPng(byte[] bytes) =>
        bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, .., 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82];
}
