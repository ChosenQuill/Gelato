using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Gelato.Services;

internal sealed class InfuseDownloadStream(IHttpContextAccessor accessor, IHttpClientFactory clients)
    : DelegatingHandler
{
    internal const string ClientName = "GelatoInfuseDownload";
    private sealed record SelectedSource(Uri Uri);

    internal static void MarkSelectedSource(
        HttpContext context, IReadOnlyList<MediaSourceInfo> sources, ILibraryManager library)
    {
        if (!InfuseDownloadAuthorizationHeader.IsStaticDownload(context.Request)
            || context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not
                { ControllerName: "Videos", ActionName: "GetVideoStream" or "GetVideoStreamByContainer" }
            || !context.TryGetAuthenticatedViewerId(out var viewer)
            || sources is not [{ Protocol: MediaProtocol.Http } source]
            || StreamLinks.AsHttpUri(source.Path) is not { } uri)
            return;

        // VersionList uses the row ID as MediaSourceInfo.ETag even when the source ID is
        // aliased to the movie. It identifies the owner here, never the file's contents.
        if (Guid.TryParse(source.ETag, out var rowId)
            && library.GetItemById(rowId) is Video row && row.IsStreamRow()
            && row.GelatoData<List<Guid>>("userIds")?.Contains(viewer) == true
            && string.Equals(row.IsShortcut ? row.ShortcutPath : row.Path, source.Path, StringComparison.Ordinal))
            context.Features.Set(new SelectedSource(uri));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var context = accessor.HttpContext;
        if (context?.Features.Get<SelectedSource>() is not { } selected
            || request.Method != HttpMethod.Get
            || !string.Equals(request.RequestUri?.AbsoluteUri, selected.Uri.AbsoluteUri, StringComparison.Ordinal)
            || !MatchesRange(context.Request, request.Headers.Range))
            return await base.SendAsync(request, ct).ConfigureAwait(false);

        context.Features.Set<SelectedSource>(null);
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
        // The stock client's automatic decompression can change the bytes to which a tag applies.
        // Use Gelato's address checks on every connection and copy only the source user agent.
        using var client = clients.CreateClient(ClientName);
        var range = request.Headers.Range;
        var conditions = context.Request.Headers.IfRange;
        bool conditional = range is not null && conditions.Count != 0;
        string scope = UriScope(selected.Uri);
        var requestedTag = conditions.Count == 1
            && EntityTagHeaderValue.TryParse(conditions[0], out var tag) && !tag.IsWeak
            ? tag.Tag : null;
        var originTag = Unwrap(requestedTag, scope);

        // A date alone cannot identify the provider behind a Jellyfin item. A foreign tag
        // (including one from an earlier source URI) also requires the whole current file.
        if (conditional && originTag is null)
            range = null;

        var response = await Fetch(range, range is null ? null : originTag).ConfigureAwait(false);
        var validator = ScopedTag(response, scope);
        if (conditional && range is not null
            && response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable
            && !string.Equals(requestedTag, validator, StringComparison.Ordinal))
        {
            // An origin may ignore If-Range, reuse a tag after redirecting to another file,
            // or omit the validator. Never append an unverifiable suffix.
            response.Dispose();
            range = null;
            response = await Fetch(null, null).ConfigureAwait(false);
            validator = ScopedTag(response, scope);
        }

        if (!IsIdentity(response) || (response.IsSuccessStatusCode && !(response.StatusCode switch
            {
                HttpStatusCode.OK => response.Content.Headers.ContentRange is null,
                HttpStatusCode.PartialContent => IsRequestedSlice(response, range),
                _ => false
            })))
        {
            response.Dispose();
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }

        if (response.IsSuccessStatusCode)
        {
            if (validator is not null)
                context.Response.Headers.ETag = validator;
            if (response.Content.Headers.LastModified is { } modified)
                context.Response.GetTypedHeaders().LastModified = modified;
        }
        return response;

        async Task<HttpResponseMessage> Fetch(RangeHeaderValue? slice, EntityTagHeaderValue? condition)
        {
            using var upstream = new HttpRequestMessage(HttpMethod.Get, selected.Uri);
            foreach (var agent in request.Headers.UserAgent)
                upstream.Headers.UserAgent.Add(agent);
            upstream.Headers.AcceptEncoding.ParseAdd("identity");
            upstream.Headers.Range = slice;
            if (condition is not null)
                upstream.Headers.IfRange = new RangeConditionHeaderValue(condition);
            return await client.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, aborted.Token)
                .ConfigureAwait(false);
        }
    }

    private static bool MatchesRange(HttpRequest incoming, RangeHeaderValue? outgoing)
    {
        var values = incoming.Headers.Range;
        if (values.Count == 0)
            return outgoing is null;
        return values.Count == 1 && outgoing?.Ranges.Count == 1
            && outgoing.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            && RangeHeaderValue.TryParse(values[0], out var range) && range.Equals(outgoing);
    }

    private static bool IsIdentity(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.All(
            encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static bool IsRequestedSlice(HttpResponseMessage response, RangeHeaderValue? range)
    {
        if (range?.Ranges.SingleOrDefault() is not { } requested
            || response.Content.Headers.ContentRange is not { From: long start, To: long end } actual
            || !actual.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || end < start
            || (response.Content.Headers.ContentLength is long length
                && (length <= 0 || end - start != length - 1)))
            return false;

        if (actual.Length is not long size)
        {
            // HTTP permits '*' for an unknown complete length. Keep the actual byte offsets.
            if (requested.From is long offset)
                return start == offset && (requested.To is null || end <= requested.To);
            return requested.To is > 0 && start == Math.Max(0L, end - (requested.To.Value - 1));
        }

        var first = requested.From ?? Math.Max(0L, size - requested.To!.Value);
        var last = requested.From is null ? size - 1 : Math.Min(size - 1, requested.To ?? long.MaxValue);
        return start == first && end == last;
    }

    // Strong ETags are scoped to an HTTP resource. A Gelato item can switch source and an
    // addon link can redirect. Bind the actual origin tag to both URIs without revealing either.
    private static string UriScope(Uri uri) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

    private static string? ScopedTag(HttpResponseMessage response, string scope)
    {
        if (!IsIdentity(response) || response.Headers.ETag is not { IsWeak: false } tag
            || tag.Tag == "*" || response.RequestMessage?.RequestUri is not { } terminal)
            return null;
        return $"\"g1.{scope}.{UriScope(terminal)}.{tag.Tag[1..]}";
    }

    private static EntityTagHeaderValue? Unwrap(string? tag, string scope)
    {
        var prefix = $"\"g1.{scope}.";
        if (tag is null || !tag.StartsWith(prefix, StringComparison.Ordinal)
            || tag.Length <= prefix.Length + 65 || tag[prefix.Length + 64] != '.')
            return null;
        return EntityTagHeaderValue.TryParse("\"" + tag[(prefix.Length + 65)..], out var origin)
            ? origin : null;
    }
}
