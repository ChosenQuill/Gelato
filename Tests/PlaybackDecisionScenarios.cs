using System.Security.Claims;
using Gelato.Controllers;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

internal static class PlaybackDecisionScenarios
{
    private sealed class Film : Movie
    {
        public bool Visible = true;
        public override bool IsVisibleStandalone(User user) => Visible;
        public override string GetClientTypeName() => nameof(Movie);
    }
    private sealed class Show : Series
    {
        public bool Visible = true;
        public override bool IsVisibleStandalone(User user) => Visible;
    }
    private sealed class Part : Episode
    {
        public override bool IsVisibleStandalone(User user) => true;
        public override string GetClientTypeName() => nameof(Episode);
    }

    public static async Task Run(string directory)
    {
        const string mode = "CHOSENFLIX_UNIFIED_PLAYBACK";
        const string owner = "CHOSENFLIX_DISCOVERY_USER_ID";
        const string pairs = "CHOSENFLIX_PLAYBACK_PAIRS";
        var previous = new[] { mode, owner, pairs }.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var viewer = new User("test", "test", "test");
        viewer.AddDefaultPermissions();
        var path = Path.Combine(directory, "test.mkv");
        T Make<T>(T item, bool remote) where T : Video
        {
            item.Id = Guid.NewGuid();
            item.Path = remote ? "gelato://stub/fixture" : path;
            item.ProviderIds = new() { ["Imdb"] = "tt1234567", ["Tvdb"] = "42" };
            if (remote) item.ProviderIds["Stremio"] = "tt1234567";
            item.Width = 1920;
            item.Height = 1080;
            item.Container = "mkv";
            item.RunTimeTicks = TimeSpan.FromMinutes(40).Ticks;
            return item;
        }
        var movie = Make(new Film(), true);
        var file = Make(new Film(), false);
        var first = new Show { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt0000001" } };
        var second = new Show { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt0000001" } };
        var episode = Make(new Part { SeriesId = first.Id, IndexNumber = 1, ParentIndexNumber = 2 }, true);
        var local = Make(new Part { SeriesId = second.Id, IndexNumber = 1, ParentIndexNumber = 2 }, false);
        var rows = new BaseItem[] { movie, file, episode, local, first, second }.ToDictionary(i => i.Id);
        BaseItem[] candidates = [movie, file];
        var users = InterfaceStub.For<IUserManager>((name, args) =>
            name == "GetUserById" && Equals(args[0], viewer.Id) ? viewer : throw new Exception(name));
        var library = InterfaceStub.For<ILibraryManager>((name, args) => name switch
        {
            "GetItemById" when args.Length == 2 && args[1] == viewer => rows.GetValueOrDefault((Guid)args[0]!),
            "GetItemList" when args[0] is InternalItemsQuery q && q.User == viewer
                && q.HasAnyProviderId?["Imdb"] == "tt1234567" => candidates,
            "GetLocalAlternateVersionIds" => Array.Empty<Guid>(),
            "GetLinkedAlternateVersions" => Array.Empty<Video>(),
            _ => throw new Exception(name)
        });
        var progress = rows.Keys.ToDictionary(id => id, _ => new UserItemData { Key = "fixture" });
        VersionResumeData? alternate = null;
        var history = InterfaceStub.For<IUserDataManager>((name, args) => name switch
        {
            "GetUserDataBatch" when args[1] == viewer => progress,
            "GetResumeUserData" when args[0] == viewer => args[1] == file ? alternate : null,
            _ => throw new Exception(name)
        });
        var request = new DefaultHttpContext();
        request.Request.QueryString = new QueryString("?userId=" + viewer.Id);
        var controller = new PlaybackDecisionController(users, library, history)
            { ControllerContext = new ControllerContext { HttpContext = request } };
        void Authenticate(Guid id, string api = "false", string? scheme = "Jellyfin") =>
            request.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new("Jellyfin-UserId", id.ToString()), new("Jellyfin-IsApiKey", api)], scheme));
        async Task Expect(Video source, string reason, Guid? target = null, bool resume = false)
        {
            var result = await controller.Decide(new(source.Id, resume), default);
            if (reason == "Denied" && result.Result is NotFoundResult) return;
            var decision = reason is "Candidate" or "Readable" or "Resume" ? "Acquired" : "Original";
            if (result.Value != new PlaybackDecisionController.Result(decision, reason, target))
                throw new Exception($"Expected {reason}, received {result.Value?.Reason ?? "no response"}");
        }

        try
        {
            Environment.SetEnvironmentVariable(owner, viewer.Id.ToString());
            Environment.SetEnvironmentVariable(mode, null);
            Authenticate(viewer.Id);
            await Expect(movie, "Denied");
            Environment.SetEnvironmentVariable(mode, "report");
            Authenticate(Guid.NewGuid());
            await Expect(movie, "Denied");
            Authenticate(viewer.Id, "true");
            await Expect(movie, "Denied");
            Authenticate(viewer.Id, "false", null);
            await Expect(movie, "Denied");
            Authenticate(viewer.Id);
            if (controller.Access() is not NoContentResult) throw new Exception("Enrollment unavailable");
            await Expect(movie, "Candidate"); // no file on disk yet
            movie.Visible = false;
            await Expect(movie, "Denied");
            movie.Visible = true;
            file.Visible = false;
            await Expect(movie, "NoMatch");
            file.Visible = true;
            await Expect(file, "NotVirtualTitle");
            Environment.SetEnvironmentVariable(mode, "auto");
            static string Digest(Video a, Video b) => Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    a.Id.ToString("N") + ":" + b.Id.ToString("N"))));
            Environment.SetEnvironmentVariable(pairs, Digest(file, movie));
            await Expect(movie, "NotEnrolled");
            var allowed = $"{Digest(movie, file)},{Digest(episode, local)}";
            Environment.SetEnvironmentVariable(pairs, allowed + "," + allowed);
            await Expect(movie, "NotEnrolled");
            Environment.SetEnvironmentVariable(pairs, allowed);
            await Expect(movie, "Unavailable");
            File.WriteAllBytes(path, [1]);
            await Expect(movie, "Readable", file.Id);
            var started = progress[file.Id];
            started.PlayCount = 1;
            started.LastPlayedDate = DateTime.UtcNow;
            started.PlaybackPositionTicks = TimeSpan.FromSeconds(16).Ticks;
            await Expect(movie, "Progress"); // older Web cannot preserve the offset
            await Expect(movie, "Resume", file.Id, resume: true);
            if (progress[movie.Id].PlaybackPositionTicks != 0 || started.PlaybackPositionTicks != TimeSpan.FromSeconds(16).Ticks)
                throw new Exception("Recommendation modified watch history");
            Environment.SetEnvironmentVariable(mode, "report");
            await Expect(movie, "Progress", resume: true);
            Environment.SetEnvironmentVariable(mode, "auto");
            Environment.SetEnvironmentVariable(pairs, Digest(episode, local));
            await Expect(movie, "NotEnrolled", resume: true);
            Environment.SetEnvironmentVariable(pairs, allowed);
            File.Delete(path);
            await Expect(movie, "Unavailable", resume: true);
            File.WriteAllBytes(path, [1]);
            alternate = new VersionResumeData(Guid.NewGuid(), started);
            await Expect(movie, "Progress", resume: true);
            alternate = null;
            progress[movie.Id].PlaybackPositionTicks = 1;
            await Expect(movie, "Progress", resume: true);
            progress[movie.Id].PlaybackPositionTicks = 0;
            started.Played = true;
            await Expect(movie, "Progress", resume: true);
            started.Played = false;
            foreach (var invalid in new long[] { -1, 0, file.RunTimeTicks!.Value, file.RunTimeTicks.Value + 1 })
            {
                started.PlaybackPositionTicks = invalid;
                await Expect(movie, "Progress", resume: true);
            }
            progress[file.Id] = new UserItemData { Key = "fixture" };
            progress[movie.Id].Played = true;
            await Expect(movie, "Progress");
            candidates = [movie, file, local];
            await Expect(movie, "Ambiguous");
            candidates = [episode, local];
            await Expect(episode, "Readable", local.Id);
            progress[local.Id].PlaybackPositionTicks = TimeSpan.FromSeconds(16).Ticks;
            await Expect(episode, "Resume", local.Id, resume: true);
            progress[local.Id].PlaybackPositionTicks = 0;
            local.ProviderIds["Tvdb"] = "43";
            await Expect(episode, "IdentityConflict");
            local.ProviderIds["Tvdb"] = "42";
            local.IndexNumberEnd = 2;
            await Expect(episode, "EpisodeOrder");
            local.IndexNumberEnd = null;
            second.DisplayOrder = "dvd";
            await Expect(episode, "EpisodeOrder");
            second.DisplayOrder = "";
            first.Visible = false;
            await Expect(episode, "SeriesConflict");
            first.Visible = true;
            second.ProviderIds["Imdb"] = "tt9000000";
            await Expect(episode, "SeriesConflict");
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }
}
