using Gelato.Decorators;
using Gelato.Filters;
using Gelato.Services;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.ScheduledTasks;

public sealed class RepairSeriesArtworkTask(
    ILibraryManager library, IProviderManager provider, IApplicationPaths paths,
    SeriesArtworkClient artwork, GelatoCache cache, ItemEditLocks locks, ILogger<RepairSeriesArtworkTask> log
) : IScheduledTask
{
    public string Name => "Repair missing series artwork";
    public string Key => "GelatoRepairSeriesArtwork";
    public string Description => "Finds primary artwork for Gelato series with a missing poster.";
    public string Category => "Gelato";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new() { Type = TaskTriggerInfoType.StartupTrigger },
        new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(3).Ticks },
    ];

    internal sealed record Candidate(string Imdb, string? Tvdb, string? Placeholder, string? Source);

    internal static Candidate? Inspect(BaseItem? item, string dataPath)
    {
        if (item is not Series series || !series.Path.IsGelatoUri() || !series.HasStremioId() || series.IsVirtualItem)
            return null;
        var stremio = series.GetProviderId("Stremio");
        var imdb = series.GetProviderId("Imdb");
        if (SeriesArtworkClient.IsImdb(stremio))
        {
            if (!string.IsNullOrEmpty(imdb) && imdb != stremio)
                return null;
            imdb = stremio;
        }
        if (!SeriesArtworkClient.IsImdb(imdb))
            return null;

        var path = series.GetImageInfo(ImageType.Primary, 0)?.Path;
        string? source = null;
        if (path is not null)
        {
            // Only the exact path emitted by ProviderManagerDecorator.BuildImageInfo is ours.
            if (path != Path.Combine(dataPath, "gelato", "images", series.Id.ToString("N"), "Primary.jpg"))
                return null;
            var file = new FileInfo(path);
            if (file.Exists && file.Length > 0)
                return null;
            var sidecar = new FileInfo(path + ".url");
            if (sidecar.Exists)
            {
                if (sidecar.Length > 4096)
                    return null;
                source = File.ReadAllText(sidecar.FullName).Trim();
            }
        }
        return new Candidate(imdb!, series.GetProviderId("Tvdb"), path, source);
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken ct)
    {
        var rows = library.GetItemIds(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series], IsVirtualItem = false, Recursive = true,
            GroupByPresentationUniqueKey = false, GroupBySeriesPresentationUniqueKey = false,
            HasAnyProviderId = new Dictionary<string, string> { ["Stremio"] = "", ["stremio"] = "" },
        });
        int repaired = 0, unresolved = 0, errors = 0;
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(100d * i / rows.Count);
                try
                {
                    var id = rows[i];
                    var candidate = Inspect(library.RetrieveItem(id), paths.DataPath);
                    if (candidate is null)
                        continue;
                    await Task.Delay(TimeSpan.FromMilliseconds(1250), ct);
                    if (!string.IsNullOrEmpty(candidate.Source)
                        && !await artwork.IsBrokenLazyAsync(candidate.Source, candidate.Imdb,
                            ImageProcessorDecorator.IsKnownDead(cache, candidate.Source), ct))
                        continue;
                    if (await artwork.FindAsync(candidate.Imdb, candidate.Tvdb, ct) is not { } poster)
                    {
                        unresolved++;
                        continue;
                    }

                    using var held = await locks.EnterAsync(id, ct);
                    var fresh = library.RetrieveItem(id);
                    if (fresh is null || Inspect(fresh, paths.DataPath) != candidate)
                        continue;
                    using var bytes = new MemoryStream(poster.Bytes, writable: false);
                    await provider.SaveImage(fresh, bytes, poster.MimeType, ImageType.Primary, 0, ct);
                    await library.UpdateImagesAsync(fresh);
                    repaired++;
                }
                catch (SeriesArtworkClient.RateLimitedException)
                {
                    log.LogWarning("Series artwork provider rate limited the repair task. Remaining items will be retried.");
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    errors++;
                    log.LogDebug("Series artwork repair deferred an item after {ErrorType}", ex.GetType().Name);
                }
            }
        }
        finally
        {
            log.LogInformation("Series artwork repair: {Repaired} repaired, {Unresolved} without a match, {Errors} deferred after errors",
                repaired, unresolved, errors);
        }
        progress.Report(100);
    }
}
