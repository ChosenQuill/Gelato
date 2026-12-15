using Gelato.Filters;
using Gelato.Services;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.ScheduledTasks;

public sealed class RepairEpisodeArtworkTask(
    ILibraryManager library, IProviderManager provider, SeriesArtworkClient artwork,
    GelatoCache cache, ItemEditLocks locks, ILogger<RepairEpisodeArtworkTask> log
) : IScheduledTask
{
    private const int Limit = 64;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(3);
    private static readonly CacheRegion Misses = new("episode-artwork-misses", TimeSpan.FromDays(1), false);

    public string Name => "Repair missing episode artwork";
    public string Key => "GelatoRepairEpisodeArtwork";
    public string Description => "Finds stills for Gelato episodes with an exact episode IMDb ID and no Primary image.";
    public string Category => "Gelato";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new() { Type = TaskTriggerInfoType.StartupTrigger },
        new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = Interval.Ticks },
    ];

    private string? MissingEpisodeId(Episode? episode)
    {
        if (!EpisodeArtwork.IsManaged(episode) || episode!.GetImageInfo(ImageType.Primary, 0) is not null)
            return null;
        var imdb = episode.GetProviderId("Imdb");
        if (!SeriesArtworkClient.IsImdb(imdb)
            || library.GetItemById<Series>(episode.SeriesId) is not { } parent
            || parent.GetProviderId("Imdb") == imdb || parent.GetProviderId("Stremio") == imdb)
            return null;
        return imdb;
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken ct)
    {
        // Two indexed ID queries exclude existing image records (including lazy placeholders)
        // before loading any episode objects or opening image files.
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, GroupByPresentationUniqueKey = false,
            GroupBySeriesPresentationUniqueKey = false,
            HasAnyProviderId = new Dictionary<string, string> { ["Imdb"] = "", ["imdb"] = "" }
        };
        var candidates = library.GetItemIds(query);
        query.ImageTypes = [ImageType.Primary];
        var missing = candidates.Except(library.GetItemIds(query)).Order().ToArray();
        // Rotate by the wall-clock interval, including after restarts. Repeated misses at the
        // beginning of the list cannot consume every pass.
        var slot = DateTime.UtcNow.Ticks / Interval.Ticks;
        var start = missing.Length == 0 ? 0 : (int)(slot * Limit % missing.Length);
        int attempted = 0, repaired = 0, errors = 0;
        for (int n = 0; n < missing.Length && attempted < Limit; n++)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(100d * Math.Max((double)n / missing.Length, (double)attempted / Limit));
            var id = missing[(start + n) % missing.Length];
            try
            {
                if (library.RetrieveItem(id) is not Episode episode
                    || MissingEpisodeId(episode) is not { } imdb || cache.Contains(Misses, imdb))
                    continue;

                attempted++;
                await Task.Delay(TimeSpan.FromMilliseconds(1250), ct);
                if (await artwork.FindEpisodeAsync(imdb, ct) is not { } still)
                {
                    cache.Set(Misses, imdb, true);
                    continue;
                }

                using var held = await locks.EnterAsync(id, ct);
                if (library.RetrieveItem(id) is not Episode fresh || fresh.SeriesId != episode.SeriesId
                    || MissingEpisodeId(fresh) != imdb)
                    continue;

                using var bytes = new MemoryStream(still.Bytes, writable: false);
                await provider.SaveImage(fresh, bytes, still.MimeType, ImageType.Primary, 0, ct);
                await library.UpdateImagesAsync(fresh);
                repaired++;
            }
            catch (SeriesArtworkClient.RateLimitedException)
            {
                log.LogWarning("Episode artwork provider rate limited this run. Remaining items will be retried.");
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                errors++;
                log.LogDebug("Episode artwork repair deferred an item after {ErrorType}", ex.GetType().Name);
            }
        }
        log.LogInformation("Episode artwork repair: {Attempted} attempted, {Repaired} repaired, {Errors} errors",
            attempted, repaired, errors);
        progress.Report(100);
    }
}
