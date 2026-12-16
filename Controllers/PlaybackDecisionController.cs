using Gelato.Services;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Gelato.Controllers;

[ApiController]
[Authorize]
[Route("gelato/playback")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlaybackDecisionController(
    IUserManager users,
    ILibraryManager library,
    IUserDataManager history
) : ControllerBase
{
    public sealed record RequestItem(Guid ItemId, bool IncludeAcquiredResume = false);
    public sealed record Result(string Decision, string Reason, Guid? ItemId = null);

    private User? EnrolledViewer(out string? mode)
    {
        mode = Environment.GetEnvironmentVariable("CHOSENFLIX_UNIFIED_PLAYBACK");
        return mode is "report" or "auto"
            && Guid.TryParse(Environment.GetEnvironmentVariable("CHOSENFLIX_DISCOVERY_USER_ID"), out var owner)
            && PlaybackPilot.IsOwner(User, owner)
            && users.GetUserById(owner) is { } viewer
            && viewer.HasPermission(PermissionKind.EnableMediaPlayback) ? viewer : null;
    }

    [HttpGet("access")]
    public IActionResult Access() => EnrolledViewer(out _) is null ? NotFound() : NoContent();

    // A pre-session recommendation only. Never rewrite a source, an active session, a
    // download or a library item. The client negotiates playback with Jellyfin as usual.
    [HttpPost("decision")]
    public async Task<ActionResult<Result>> Decide([FromBody] RequestItem request, CancellationToken ct)
    {
        if (EnrolledViewer(out var mode) is not { } viewer)
            return NotFound();

        BaseItem? Visible(Guid id) =>
            id != Guid.Empty && library.GetItemById<BaseItem>(id, viewer) is { } item
            && item.IsVisibleStandalone(viewer) ? item : null;

        if (Visible(request.ItemId) is not Video original)
            return NotFound();

        static Result Keep(string reason) => new("Original", reason);
        if (original is not (Movie or Episode) || original.PrimaryVersionId != null
            || !original.HasStremioId() || !original.Path.IsGelatoUri() || original.IsStreamRow())
            return Keep("NotVirtualTitle");

        var keys = PlaybackPilot.ProviderKeys(original);
        if (keys.Count == 0)
            return Keep("UnknownIdentity");

        const int limit = 16;
        var matches = library.GetItemList(new InternalItemsQuery
        {
            User = viewer,
            IncludeItemTypes = [original.GetBaseItemKind()],
            HasAnyProviderId = keys,
            Recursive = true,
            GroupByPresentationUniqueKey = false,
            GroupBySeriesPresentationUniqueKey = false,
            IncludeAlternateVersions = true,
            ExcludeTags = [GelatoManager.StreamTag],
            IsDeadPerson = true, // bypass Gelato listing transformations
            Limit = limit
        });
        if (matches.Count >= limit)
            return Keep("Ambiguous");

        var candidates = matches.Select(item => item.Id).Distinct().Where(id => id != original.Id)
            .Select(Visible).OfType<Video>().Where(v => !v.IsStreamRow()).ToArray();
        if (candidates.Length == 0)
            return Keep("NoMatch");
        if (candidates.Length != 1)
            return Keep("Ambiguous");

        var file = candidates[0];
        if (PlaybackPilot.Rejection(original, file, id => Visible(id) as Series) is { } reason)
            return Keep(reason);
        if (library.GetLocalAlternateVersionIds(file).Any()
            || library.GetLinkedAlternateVersions(file).Any())
            return Keep("Ambiguous");

        // A plain GetUserData on a row loaded without its user-data join returns blank
        // state. The batch API queries missing rows. Check version-specific resumes too.
        var data = history.GetUserDataBatch([original, file], viewer);
        bool HasProgress(Video item) => data.GetValueOrDefault(item.Id) is not
            { PlaybackPositionTicks: 0, Played: false, PlayCount: 0, LastPlayedDate: null };
        if (HasProgress(original) || history.GetResumeUserData(viewer, original) != null)
            return Keep("Progress");

        // Older clients always start a substitute at zero. Only a resume-aware client
        // can continue the exact file's own offset. Jellyfin increments PlayCount on
        // start, so Played, not PlayCount, distinguishes a completed watch.
        var resume = HasProgress(file);
        if (resume && (mode != "auto" || !request.IncludeAcquiredResume
            || data.GetValueOrDefault(file.Id) is not { Played: false, PlaybackPositionTicks: > 0 } state
            || !(state.PlaybackPositionTicks < file.RunTimeTicks)
            || history.GetResumeUserData(viewer, file) != null))
            return Keep("Progress");

        if (mode == "report")
            return new Result("Acquired", "Candidate");
        if (!PlaybackPilot.Enrolled(
            Environment.GetEnvironmentVariable("CHOSENFLIX_PLAYBACK_PAIRS"), original.Id, file.Id))
            return Keep("NotEnrolled");
        if (!await PlaybackPilot.Readable(file.Path, ct))
            return Keep("Unavailable");
        return new Result("Acquired", resume ? "Resume" : "Readable", file.Id);
    }
}
