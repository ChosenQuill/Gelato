using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Gelato;
using Gelato.Decorators;
using Gelato.Filters;
using Gelato.ScheduledTasks;
using Gelato.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

internal static class EpisodeArtworkScenarios
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task Run(string directory)
    {
        var parent = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Imdb"] = "tt9000000" } };
        Episode NewEpisode(string imdb = "tt9000001") => new()
        {
            Id = Guid.NewGuid(), SeriesId = parent.Id, Path = "gelato://episode/fixture",
            ProviderIds = new() { ["Stremio"] = "tt9000000:1:1", ["Imdb"] = imdb }
        };
        var absent = NewEpisode();
        var sameSeries = NewEpisode("tt9000000");
        var noMatch = NewEpisode("tt9000002");
        var lazy = NewEpisode("tt9000003");
        var local = NewEpisode("tt9000004");
        local.Path = "/media/fixture";
        var orphan = NewEpisode("tt9000005");
        orphan.SeriesId = Guid.NewGuid();
        var blocked = NewEpisode("tt9000006");
        var episodes = new[] { absent, sameSeries, noMatch, lazy, local, orphan, blocked };
        var items = episodes.Cast<BaseItem>().Append(parent).ToDictionary(item => item.Id);

        string FileWithBytes(string name, params byte[] bytes)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        var poster = FileWithBytes("parent-primary.jpg", 1);
        var backdrop = FileWithBytes("parent-backdrop.jpg", 2);
        var still = FileWithBytes("episode-still.jpg", 3);
        var placeholder = FileWithBytes("episode-empty.jpg");
        const string source = "https://fixture.invalid/episode-still";
        File.WriteAllText(placeholder + ".url", source);
        void Set(BaseItem item, ImageType type, string path) =>
            item.SetImage(new ItemImageInfo { Type = type, Path = path, Width = 320, Height = 180 }, 0);
        Set(parent, ImageType.Primary, poster);
        Set(parent, ImageType.Backdrop, backdrop);
        Set(lazy, ImageType.Primary, placeholder);

        var denied = Guid.NewGuid();
        var parentReads = 0;
        var updates = new List<Guid>();
        var library = InterfaceStub.For<ILibraryManager>((method, args) =>
        {
            if (method == "GetItemIds")
            {
                var q = (InternalItemsQuery)args[0]!;
                return episodes.Where(e => q.ImageTypes.Length == 0 || e.GetImageInfo(ImageType.Primary, 0) != null)
                    .Select(e => e.Id).ToArray();
            }
            if (method is "GetItemById" or "RetrieveItem")
            {
                var id = (Guid)args[0]!;
                if (id == parent.Id) parentReads++;
                if (args.Length == 2 && Equals(args[1], denied) && (id == blocked.Id || id == parent.Id))
                    return null;
                return items.GetValueOrDefault(id);
            }
            if (method == "UpdateImagesAsync")
            {
                updates.Add(((BaseItem)args[0]!).Id);
                return Task.CompletedTask;
            }
            throw new NotSupportedException(method);
        });
        var cache = new GelatoCache(new ItemWriteCounter(), NullLogger<GelatoCache>.Instance);
        var requests = new HttpContextAccessor();
        var paths = InterfaceStub.For<IApplicationPaths>((_, _) => directory);
        var manager = new GelatoManager(NullLoggerFactory.Instance, null!, null!, null!, null!, library,
            null!, paths, null!, null!, null!, null!, cache, null!);
        var users = InterfaceStub.For<IUserManager>((_, _) => null);
        var filter = new ImageResourceFilter(null!, manager, library, users, paths, NullLogger<ImageResourceFilter>.Instance, cache);

        var remoteAttempts = 0;
        var canResolve = false;
        var provider = InterfaceStub.For<IProviderManager>((method, args) =>
        {
            if (method != "SaveImage" || args[1] as string != source)
                throw new InvalidOperationException("Unexpected lazy image request");
            remoteAttempts++;
            if (!canResolve) throw new HttpRequestException("Unpublished still", null, HttpStatusCode.NotFound);
            Set(lazy, ImageType.Primary, still);
            return Task.CompletedTask;
        });
        var edits = new ItemEditLocks();
        var providerDecorator = new ProviderManagerDecorator(provider, paths, edits, NullLogger<ProviderManagerDecorator>.Instance);
        var inner = InterfaceStub.For<IImageProcessor>((method, args) =>
        {
            if (method == "GetImageCacheTag") return Path.GetFileName(((ItemImageInfo)args[1]!).Path);
            if (method != "ProcessImage") throw new NotSupportedException(method);
            var options = (ImageProcessingOptions)args[0]!;
            Check(options.MaxWidth == 384, "Native resize options lost");
            return Task.FromResult((options.Image.Path, "image/jpeg", DateTime.UtcNow));
        });
        var renderer = new ImageProcessorDecorator(inner, paths, new(() => providerDecorator), new(() => library),
            NullLogger<ImageProcessorDecorator>.Instance, cache, requests);
        BaseItemDto Dto(BaseItem item) => new() { Id = item.Id, Type = item.GetBaseItemKind() };
        var dtoInner = InterfaceStub.For<IDtoService>((method, args) => method switch
        {
            "GetBaseItemDto" => Dto((BaseItem)args[0]!),
            "GetBaseItemDtos" => ((IReadOnlyList<BaseItem>)args[0]!).Reverse().Select(Dto).ToArray(),
            _ => throw new NotSupportedException(method)
        });
        var dtos = new DtoServiceDecorator(dtoInner, new(() => manager), requests, library, null!, null!, renderer);
        var images = new DtoOptions(false);
        var bulk = dtos.GetBaseItemDtos([local, sameSeries, absent], images);
        Check(parentReads == 1, "Bulk projection should load shared parent only once");
        Check(bulk[0].Id == absent.Id && bulk[0].ImageTags[ImageType.Primary] == Path.GetFileName(backdrop)
            && bulk[1].ImageTags[ImageType.Primary] == Path.GetFileName(backdrop)
            && bulk[2].ImageTags is null, "Bulk projection did not follow item IDs");
        // /Items always hydrates the stored path on the Episode. Without Fields=Path,ProviderIds,
        // the outgoing DTO has neither, and the source has no joined provider-ID rows.
        var projected = NewEpisode();
        projected.ProviderIds.Clear();
        var otherScheme = NewEpisode();
        otherScheme.Path = "https://fixture.invalid/episode";
        var noSourcePath = NewEpisode();
        noSourcePath.Path = null;
        var alternate = NewEpisode();
        alternate.PrimaryVersionId = Guid.NewGuid();
        var lean = dtos.GetBaseItemDtos([projected, local, otherScheme, noSourcePath, alternate], images);
        Check(lean.All(dto => dto.Path is null && dto.ProviderIds is not { Count: > 0 }), "Lean DTO exposed item fields");
        Check(lean.Single(dto => dto.Id == projected.Id).ImageTags?.GetValueOrDefault(ImageType.Primary)
                == Path.GetFileName(backdrop), "Lean episode list lost inherited Primary without Fields=ProviderIds");
        Check(lean.Where(dto => dto.Id != projected.Id).All(dto => dto.ImageTags is null),
            "Lean projection crossed a non-Gelato path or alternate version");
        Check(dtos.GetBaseItemDto(projected, new DtoOptions(false) { Fields = [MediaBrowser.Model.Querying.ItemFields.ProviderIds] })
            .ImageTags is null, "Missing provider ID treated as omitted when the field was requested");
        Check(dtos.GetBaseItemDto(absent, images).ImageTags[ImageType.Primary] == Path.GetFileName(backdrop),
            "Single DTO did not advertise series backdrop");
        Check(dtos.GetBaseItemDto(orphan, images).ImageTags is null, "Orphan received art");
        foreach (var options in new[] { new DtoOptions(false) { EnableImages = false },
            new DtoOptions(false) { ImageTypes = [ImageType.Thumb] }, new DtoOptions(false) { ImageTypeLimit = 0 } })
            Check(dtos.GetBaseItemDto(absent, options).ImageTags is null, "Disabled image projection");

        // Model the two boundaries of ImageController: item/image lookup before ProcessImage,
        // followed by tagged cache policy and conditional response selection afterwards.
        async Task<(string? Path, bool Cacheable)> Request(Episode episode, Guid viewer = default, string type = "Primary")
        {
            var context = new DefaultHttpContext();
            requests.HttpContext = context;
            if (viewer != Guid.Empty)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", viewer.ToString())], "test"));
            context.Request.Headers.IfNoneMatch = "\"old-tag\"";
            context.Request.Headers.IfModifiedSince = DateTime.UtcNow.ToString("R");
            context.Request.QueryString = new QueryString("?tag=old-tag&maxWidth=384");
            var route = new RouteData();
            route.Values["itemId"] = episode.Id.ToString("N");
            route.Values["imageType"] = type;
            context.Request.RouteValues = route.Values;
            var action = new ActionContext(context, route, new ControllerActionDescriptor { ActionName = "GetItemImage" });
            var execution = new ResourceExecutingContext(action, [], new List<IValueProviderFactory>());
            string? body = null;
            await filter.OnResourceExecutionAsync(execution, async () =>
            {
                var id = Guid.Parse((string)route.Values["itemId"]!);
                var item = library.GetItemById<BaseItem>(id, viewer);
                var imageType = Enum.Parse<ImageType>((string)route.Values["imageType"]!);
                if (item?.GetImageInfo(imageType, 0) is { } image)
                {
                    var output = await renderer.ProcessImage(new ImageProcessingOptions
                    {
                        Item = item, ItemId = id, Image = image, MaxWidth = 384, ImageIndex = 0
                    });
                    body = output.Path;
                }
                return new ResourceExecutedContext(action, []);
            });
            var cacheable = context.Request.Headers.CacheControl != "no-cache";
            if (!cacheable)
                Check(!context.Request.Headers.ContainsKey("If-None-Match") && !context.Request.Headers.ContainsKey("If-Modified-Since"),
                    "Inherited response retained episode validators");
            return (body, cacheable);
        }

        Check(await Request(absent) == (backdrop, false), "Anonymous missing episode fallback");
        Check(await Request(absent, Guid.NewGuid()) == (backdrop, false), "Authenticated missing episode fallback");
        Check(await Request(blocked, denied) == (null, true) && await Request(absent, denied) == (null, true),
            "Artwork escaped episode or parent visibility");
        Check(await Request(orphan) == (null, true) && await Request(local) == (null, true)
            && await Request(absent, type: "Thumb") == (null, true), "Unexpected inheritance");
        Check(await Request(lazy) == (backdrop, false) && remoteAttempts == 1, "First lazy failure was not recoverable");
        Check(await Request(lazy) == (backdrop, false) && remoteAttempts == 1, "Negative cache repeated lazy request");
        Check(lazy.GetImageInfo(ImageType.Primary, 0)?.Path == placeholder && updates.Count == 0
            && absent.GetImageInfo(ImageType.Primary, 0) == null, "Serving inherited art mutated library state");
        File.Delete(backdrop);
        Check(await Request(absent) == (poster, false)
            && dtos.GetBaseItemDto(absent, images).ImageTags[ImageType.Primary] == Path.GetFileName(poster),
            "Poster-only series fallback disagrees between listing and image route");
        cache.Remove(GelatoCache.Images, source);
        canResolve = true;
        Check(await Request(lazy) == (still, true) && remoteAttempts == 2, "Recovered lazy still lost native caching");
        Check(await Request(lazy) == (still, true) && remoteAttempts == 2, "Real still caused another fetch");

        await ExerciseTask(absent, sameSeries, noMatch, lazy, local, orphan, blocked, library, cache, edits, directory);
    }

    private static async Task ExerciseTask(Episode target, Episode sameSeries, Episode noMatch, Episode lazy, Episode local,
        Episode orphan, Episode blocked, ILibraryManager library, GelatoCache cache, ItemEditLocks edits, string directory)
    {
        blocked.ProviderIds["Imdb"] = "not-an-imdb-id";
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAAAAACPAi4CAAAAG0lEQVR4nO3BgQAAAADDoPlT3+AEVQEAAAB8AxBAAAFGOA0dAAAAAElFTkSuQmCC");
        var ids = new List<string>();
        var downloads = 0;
        using var http = new HttpClient(new Responses(uri =>
        {
            if (uri.Host == "v3.sg.media-imdb.com")
            {
                var id = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
                ids.Add(id);
                var matches = new List<object>
                {
                    new { id, qid = "tvSeries", i = new { imageUrl = "https://m.media-amazon.com/series" } },
                    new { id = "tt9000999", qid = "tvEpisode", i = new { imageUrl = "https://m.media-amazon.com/other" } }
                };
                if (id == target.ProviderIds["Imdb"])
                    matches.Add(new { id, qid = "tvEpisode", i = new { imageUrl = "https://m.media-amazon.com/still" } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    JsonSerializer.Serialize(new { d = matches }), Encoding.UTF8, "application/json") };
            }
            Check(uri.ToString() == "https://m.media-amazon.com/still", "Wrong episode art requested");
            downloads++;
            var image = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) };
            image.Content.Headers.ContentType = new("image/png");
            return image;
        }));
        var decode = InterfaceStub.For<IImageProcessor>((method, _) => method == "GetImageDimensions"
            ? new ImageDimensions(64, 64) : "valid-hash");
        var saves = 0;
        var save = InterfaceStub.For<IProviderManager>((method, args) =>
        {
            Check(method == "SaveImage" && ReferenceEquals(args[0], target) && args[1] is MemoryStream bytes
                && bytes.ToArray().SequenceEqual(png), "Non-target image save");
            target.SetImage(new ItemImageInfo { Path = Path.Combine(directory, "saved.png"), Type = ImageType.Primary }, 0);
            saves++;
            return Task.CompletedTask;
        });
        var task = new RepairEpisodeArtworkTask(library, save, new SeriesArtworkClient(http, decode),
            cache, edits, NullLogger<RepairEpisodeArtworkTask>.Instance);
        await task.ExecuteAsync(new Progress<double>(), default);
        await task.ExecuteAsync(new Progress<double>(), default);
        Check(ids.Order().SequenceEqual(new[] { target.ProviderIds["Imdb"], noMatch.ProviderIds["Imdb"] }.Order()),
            "Retried known miss or looked up ineligible episode");
        Check(saves == 1 && downloads == 1, "Exact episode still not saved once");
    }
}
