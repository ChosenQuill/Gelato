using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;

namespace Gelato.Services;

internal sealed record EpisodeArtwork(Series Series, ItemImageInfo Image)
{
    private static readonly ImageType[] Preferred = [ImageType.Backdrop, ImageType.Thumb, ImageType.Primary];

    internal static bool IsManaged(BaseItem? item) =>
        IsGelatoEpisode(item) && item!.HasStremioId();

    internal static bool IsGelatoEpisode(BaseItem? item) =>
        item is Episode { SeriesId: var seriesId, PrimaryVersionId: null }
        && seriesId != Guid.Empty && item.Path.IsGelatoUri() && !item.IsStreamRow();

    internal static bool HasBytes(ItemImageInfo? image) =>
        image is { IsLocalFile: true, Path: { Length: > 0 } path }
        && new FileInfo(path) is { Exists: true, Length: > 0 };

    internal static EpisodeArtwork? From(Series? series)
    {
        if (series is not null)
        {
            foreach (var type in Preferred)
            {
                var image = series.GetImageInfo(type, 0);
                if (HasBytes(image))
                    return new EpisodeArtwork(series, image!);
            }
        }
        return null;
    }

    // The renderer reads request Cache-Control after processing. Its immutable tag and
    // conditional 304 logic describe the episode still, never these temporary series bytes.
    internal static void DisableCaching(HttpRequest request)
    {
        request.Headers.CacheControl = "no-cache";
        request.Headers.Remove("If-None-Match");
        request.Headers.Remove("If-Modified-Since");
    }

    // Only the resource filter can set this, after authorizing both items for this request.
    internal sealed record Request(Guid EpisodeId, EpisodeArtwork Parent);
}
