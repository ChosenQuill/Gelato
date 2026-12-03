using System.Net;
using System.Net.Http.Headers;
using Gelato.Services;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Gelato.Filters;

public sealed class DownloadFilter(
    ILibraryManager library,
    IUserManager userManager,
    IMediaSourceManager mediaSourceManager,
    IHttpClientFactory httpClientFactory,
    ILogger<DownloadFilter> log
) : IAsyncActionFilter
{
    // How long one stream gets to answer with its headers. A dead debrid link used to hold the
    // download for HttpClient's 100 s and end in a 500; the body itself streams without a limit.
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(10);

    public async Task OnActionExecutionAsync(
        ActionExecutingContext ctx,
        ActionExecutionDelegate next
    )
    {
        if (ctx.GetActionName() != "GetDownload" || !ctx.TryGetRouteGuid(out var guid))
        {
            await next();
            return;
        }

        // An API key authenticates without a user, and Jellyfin still puts a UserId claim on the
        // request: the empty guid. GetUserById throws on that, which turned every download made
        // with an API key into a 400 (lostb1t/Gelato#187). TryGetUserId leaves the user null
        // instead, and Jellyfin's own GetDownload carries a null user through, so this does too:
        // without a user the first of all the item's streams is served, not one user's.
        User? user = ctx.TryGetUserId(out var userId) ? userManager.GetUserById(userId) : null;

        var mediaSourceIdStr = ctx.HttpContext.Items["MediaSourceId"] as string;
        var hasMediaSourceId =
            Guid.TryParse(mediaSourceIdStr, out var mediaSourceId) && mediaSourceId != Guid.Empty;

        var item = library.GetItemById<Video>(hasMediaSourceId ? mediaSourceId : guid, user);

        if (item != null && item.HasStremioId())
        {
            // A client that named a stream row, as the item or as its media source, gets that
            // stream or nothing. For the movie or episode its streams are tried in Gelato's order
            // (a row named as the item used to get the first stream of its title).
            var paths =
                item.IsStremioNonPrimary()
                    ? [item.Path]
                    : mediaSourceManager
                        .GetStaticMediaSources(item, true, user)
                        .Select(s => s.Path)
                        .ToList();

            // Streams are only synced for a user. A title nobody has opened yet has none without
            // one, and its own gelato:// path is nothing to fetch.
            var streamUris = paths
                .Select(StreamLinks.AsHttpUri)
                .Where(u => u != null)
                .Take(StreamLinks.MaxStreams)
                .ToList();

            if (streamUris.Count > 0)
            {
                var aborted = ctx.HttpContext.RequestAborted;
                var client = httpClientFactory.CreateClient(StreamHosts.ClientName);
                var requestHeaders = ctx.HttpContext.Request.Headers;
                var response = ctx.HttpContext.Response;
                // Match Jellyfin's local-file behavior for unsupported units and multiple ranges.
                var range =
                    RangeHeaderValue.TryParse(requestHeaders.Range.ToString(), out var parsed)
                    && parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                    && parsed.Ranges.Count == 1
                        ? parsed
                        : null;
                RangeConditionHeaderValue? ifRange = null;
                if (range is not null)
                    RangeConditionHeaderValue.TryParse(
                        requestHeaders.IfRange.ToString(),
                        out ifRange
                    );

                for (var i = 0; i < streamUris.Count; i++)
                {
                    var streamUri = streamUris[i]!;
                    var resp = await StreamLinks.TryGetAsync(
                        client,
                        streamUri,
                        HeadersTimeout,
                        aborted,
                        range,
                        ifRange
                    );
                    var contentRange = resp?.Content.Headers.ContentRange;
                    if (
                        range is not null
                        && resp?.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    )
                    {
                        if (
                            contentRange is { HasLength: true, HasRange: false }
                            && contentRange.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                        )
                            response.Headers.ContentRange = contentRange.ToString();

                        resp.Dispose();
                        ctx.Result = new StatusCodeResult(StatusCodes.Status416RangeNotSatisfiable);
                        return;
                    }

                    // The origin owns the range. FileStreamResult cannot seek an HTTP body.
                    var partial =
                        resp?.StatusCode == HttpStatusCode.PartialContent
                        && range is not null
                        && contentRange is { HasRange: true }
                        && contentRange.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase);
                    if (resp is null || (resp.StatusCode != HttpStatusCode.OK && !partial))
                    {
                        // No URL in the log: stream links carry the debrid key.
                        log.LogWarning(
                            "Download of {Item}: stream {Index} of {Count} did not answer ({Reason})",
                            item.Name,
                            i + 1,
                            streamUris.Count,
                            resp is null ? "no response" : $"status {(int)resp.StatusCode}"
                        );
                        resp?.Dispose();
                        continue;
                    }

                    response.RegisterForDispose(resp);

                    var stream = await resp.Content.ReadAsStreamAsync(aborted);

                    var contentType =
                        resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";

                    var fileName = resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        fileName = Path.GetFileName(streamUri.AbsolutePath);
                        if (string.IsNullOrWhiteSpace(fileName))
                            fileName = "download";
                    }

                    response.ContentLength = resp.Content.Headers.ContentLength;
                    if (partial)
                        response.Headers.ContentRange = contentRange!.ToString();
                    response.StatusCode = (int)resp.StatusCode;
                    if (
                        partial
                        || resp.Headers.AcceptRanges.Contains(
                            "bytes",
                            StringComparer.OrdinalIgnoreCase
                        )
                    )
                        response.Headers.AcceptRanges = "bytes";
                    if (resp.Headers.ETag is { } etag)
                        response.Headers.ETag = etag.ToString();
                    if (resp.Content.Headers.LastModified is { } modified)
                        response.GetTypedHeaders().LastModified = modified;

                    ctx.Result = new FileStreamResult(stream, contentType)
                    {
                        FileDownloadName = fileName,
                    };
                    return;
                }

                aborted.ThrowIfCancellationRequested();
                ctx.Result = new ContentResult
                {
                    StatusCode = StatusCodes.Status502BadGateway,
                    Content = "None of the title's streams answered. Try again later.",
                    ContentType = "text/plain",
                };
                return;
            }

            if (item.IsGelatoPlaybackItem())
            {
                ctx.Result = new NotFoundResult();
                return;
            }
        }

        await next();
    }
}
