using System.Threading.RateLimiting;
using Gelato.Decorators.MediaSources;
using Gelato.Services;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

// Streamyfin posts every episode at once when downloading a season. Prepare cold episode rows
// asynchronously before Jellyfin's synchronous version listing, which deliberately sheds load.
internal sealed class SeasonDownloadPreparation(GelatoManager manager, ILibraryManager library)
{
    private readonly ConcurrencyLimiter _lookups = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 2,
        QueueLimit = 256,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    private sealed record Lookup(Guid Item, Guid Viewer);

    internal static bool AlreadyLookedUp(HttpContext context, Guid item, Guid viewer) =>
        context.Features.Get<Lookup>() is { } done && done.Item == item && done.Viewer == viewer;

    // False means the filter has supplied an HTTP error and must short-circuit the action.
    internal async Task<bool> PrepareAsync(ActionExecutingContext ctx, User? viewer)
    {
        if (viewer is null || ctx.GetActionName() != "GetPostedPlaybackInfo"
            || !string.Equals(ctx.HttpContext.User.FindFirst("Jellyfin-Client")?.Value, "Streamyfin",
                StringComparison.OrdinalIgnoreCase)
            || !ctx.ActionArguments.TryGetValue("playbackInfoDto", out var dto) || dto is null
            || dto.GetType().GetProperty("DeviceProfile")?.GetValue(dto) is not DeviceProfile { Name: "1. MPV Download" }
            || (ctx.ActionArguments.TryGetValue("userId", out var queryUser) && queryUser is Guid q && q != viewer.Id)
            || (dto.GetType().GetProperty("UserId")?.GetValue(dto) is Guid bodyUser && bodyUser != viewer.Id)
            || !ctx.TryGetRouteGuid(out var itemId)
            || library.GetItemById<BaseItem>(itemId, viewer) is not Episode { PrimaryVersionId: null } episode
            || !episode.IsGelatoPlaybackItem() || episode.IsStreamRow())
            return true;

        if (!viewer.HasPermission(PermissionKind.EnableMediaPlayback)
            || !viewer.HasPermission(PermissionKind.EnableContentDownloading))
        {
            ctx.Result = new ForbidResult();
            return false;
        }

        var key = StreamSyncOnOpen.SyncCacheKey(episode, viewer.Id);
        if (manager.HasStreamSync(key, itemId))
            return true;

        var ct = ctx.HttpContext.RequestAborted;
        using var slot = await _lookups.AcquireAsync(1, ct);
        if (!slot.IsAcquired)
            return TemporarilyUnavailable(ctx, TimeSpan.FromSeconds(15));
        if (manager.HasStreamSync(key, itemId))
            return true;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var generation = manager.CacheGeneration;
                var count = await manager.SyncStreams(episode, viewer.Id, ct);
                if (count > 0)
                    manager.SetStreamSync(key, generation);
                // A genuine empty answer is final for this POST. Jellyfin may list versions
                // more than once while negotiating, and must not issue another lookup for it.
                ctx.HttpContext.Features.Set(new Lookup(itemId, viewer.Id));
                return true;
            }
            catch (StreamRateLimitException ex)
            {
                var delay = ex.Delay > TimeSpan.FromSeconds(1) ? ex.Delay : TimeSpan.FromSeconds(1);
                if (attempt >= 2 || delay > TimeSpan.FromSeconds(30))
                    return TemporarilyUnavailable(ctx, delay);
                await Task.Delay(delay, ct);
            }
            catch (HttpRequestException)
            {
                ctx.Result = new StatusCodeResult(StatusCodes.Status502BadGateway);
                return false;
            }
        }
    }

    private static bool TemporarilyUnavailable(ActionExecutingContext ctx, TimeSpan delay)
    {
        ctx.HttpContext.Response.Headers.RetryAfter =
            Math.Ceiling(delay.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        ctx.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        return false;
    }
}
