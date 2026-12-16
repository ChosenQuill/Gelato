using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Gelato.Decorators;
using Gelato.Filters;
using Gelato.ScheduledTasks;
using Gelato.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;

// Run with dotnet run --project Tests/SeriesArtwork.csproj. Every HTTP response is synthetic.
var directory = Directory.CreateTempSubdirectory();
try
{
    await PlaybackDecisionScenarios.Run(directory.FullName);
    Console.WriteLine("Playback decision scenarios passed.");
    await Run(directory.FullName);
    Console.WriteLine("Series artwork repair scenarios passed.");
    await EpisodeArtworkScenarios.Run(directory.FullName);
    Console.WriteLine("Episode artwork scenarios passed.");
}
finally
{
    directory.Delete(true);
}

static async Task Run(string dataPath)
{
    void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    Series Row(int n) => new()
    {
        Id = Guid.NewGuid(), Path = $"gelato://series/fixture-{n}",
        ProviderIds = new() { ["Stremio"] = $"tt{n:D7}", ["Imdb"] = $"tt{n:D7}", ["Tvdb"] = "42" }
    };
    void SetImage(Series item, string path) => item.SetImage(new ItemImageInfo { Path = path, Type = ImageType.Primary }, 0);
    string Placeholder(Series item, string source)
    {
        var directory = Directory.CreateDirectory(Path.Combine(dataPath, "gelato", "images", item.Id.ToString("N")));
        var path = Path.Combine(directory.FullName, "Primary.jpg");
        File.WriteAllBytes(path, []);
        File.WriteAllText(path + ".url", source);
        SetImage(item, path);
        return path;
    }

    var ended = Row(1);
    ended.Status = SeriesStatus.Ended;
    var dead = Row(2);
    Placeholder(dead, "https://images.metahub.space/poster/small/tt0000002/img");
    var retry = Row(3);
    var local = Row(4);
    local.Path = "/media/fixture";
    var custom = Row(5);
    var uploaded = Path.Combine(dataPath, "custom.png");
    File.WriteAllBytes(uploaded, [42]);
    SetImage(custom, uploaded);
    var conflict = Row(6);
    conflict.ProviderIds["Imdb"] = "tt0000099";
    var healthy = Row(7);
    var lazyUrl = "https://images.metahub.space/poster/small/tt0000007/img";
    var healthyPath = Placeholder(healthy, lazyUrl);
    var untrusted = Row(8);
    Placeholder(untrusted, "https://addon.invalid/private-poster");
    var race = Row(9);
    var redirected = Row(10);
    var wrongId = Row(11);
    var secondHop = Row(12);
    var found = Row(13);
    var otherHost = Row(14);
    foreach (var item in new[] { wrongId, secondHop, found, otherHost })
        Placeholder(item, $"https://images.metahub.space/poster/small/{item.ProviderIds["Imdb"]}/img");
    var rows = new[] { ended, dead, retry, local, custom, conflict, healthy, untrusted, race, redirected,
        wrongId, secondHop, found, otherHost };
    var phase = 1;
    var requests = new List<Uri>();
    var saved = new List<Guid>();
    var persisted = new List<Guid>();
    // A generated monochrome 64x64 PNG.
    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAAAAACPAi4CAAAAG0lEQVR4nO3BgQAAAADDoPlT3+AEVQEAAAB8AxBAAAFGOA0dAAAAAElFTkSuQmCC");
    var corrupt = png.ToArray();
    corrupt[40] ^= 0xff;
    var decodeFailures = 0;

    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
    static HttpResponseMessage Image(byte[] bytes)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        message.Content.Headers.ContentType = new("image/png");
        return message;
    }
    using var http = new HttpClient(new Responses(uri =>
    {
        requests.Add(uri);
        var path = uri.AbsolutePath;
        static HttpResponseMessage Redirect(HttpStatusCode status, string target) =>
            new(status) { Headers = { Location = new Uri(target) } };
        if (uri.Host == "images.metahub.space")
        {
            var live = "https://live.metahub.space" + path;
            return path.Split('/')[3] switch
            {
                "tt0000002" => Redirect(HttpStatusCode.TemporaryRedirect, live),
                "tt0000007" => Redirect(HttpStatusCode.PermanentRedirect, live),
                "tt0000011" => Redirect(HttpStatusCode.Found, "https://live.metahub.space/poster/small/tt9999999/img"),
                "tt0000012" => Redirect(HttpStatusCode.MovedPermanently, live),
                "tt0000013" => Redirect(HttpStatusCode.Found, live),
                "tt0000014" => Redirect(HttpStatusCode.TemporaryRedirect, "https://other.invalid" + path),
                _ => throw new InvalidOperationException("Unexpected placeholder")
            };
        }
        if (uri.Host == "live.metahub.space")
            return path.Split('/')[3] switch
            {
                "tt0000002" => new(HttpStatusCode.NotFound),
                "tt0000007" or "tt0000013" => Image(png),
                "tt0000012" => Redirect(HttpStatusCode.TemporaryRedirect, "https://other.invalid" + path),
                _ => throw new InvalidOperationException("Unexpected redirect target")
            };
        if (uri.Host == "api.tvmaze.com")
        {
            if (uri.Query == "?imdb=tt0000010")
                return new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://other.invalid/shows/1") } };
            if (path == "/lookup/shows")
            {
                var id = uri.Query.Split('=').Last();
                return new(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("/shows/" + id[2..], UriKind.Relative) } };
            }
            var number = int.Parse(path.Split('/').Last());
            return Json(new
            {
                externals = new { imdb = $"tt{number:D7}", thetvdb = number == 2 ? 99 : 42 },
                image = new { original = number switch
                {
                    1 => "https://static.tvmaze.com/corrupt.png",
                    2 => "https://static.tvmaze.com/wrong-show.png",
                    3 when phase == 1 => null,
                    _ => "https://static.tvmaze.com/ok.png"
                } }
            });
        }
        if (uri.Host == "v3.sg.media-imdb.com")
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var candidates = new List<object>
            {
                new { id = "tt9999999", qid = "tvSeries", i = new { imageUrl = "https://m.media-amazon.com/wrong-show.png" } },
                new { id, qid = "movie", i = new { imageUrl = "https://m.media-amazon.com/wrong-type.png" } }
            };
            if (id is "tt0000001" or "tt0000002")
                candidates.Add(new { id, qid = "tvMiniSeries", i = new { imageUrl = "https://m.media-amazon.com/ok.png" } });
            return Json(new { d = candidates });
        }
        if (uri.Host is "m.media-amazon.com" or "static.tvmaze.com")
        {
            if (path == "/corrupt.png") return Image(corrupt);
            if (path == "/ok.png") return Image(png);
        }
        throw new InvalidOperationException("Unexpected HTTP destination");
    }));

    var processor = InterfaceStub.For<IImageProcessor>((method, args) =>
    {
        var path = (string)args[0]!;
        if (method == "GetImageDimensions") return new ImageDimensions(64, 64);
        if (method != "GetImageBlurHash") throw new NotSupportedException(method);
        if (Path.GetExtension(path) != ".png" || !File.ReadAllBytes(path).SequenceEqual(png))
        {
            decodeFailures++;
            throw new InvalidDataException("Fixture decoder rejected the artwork");
        }
        return "hash";
    });
    var readsOfRace = 0;
    var library = InterfaceStub.For<ILibraryManager>((method, args) =>
    {
        if (method == "GetItemIds") return rows.Select(item => item.Id).ToArray();
        var item = method == "RetrieveItem" ? rows.Single(row => row.Id == (Guid)args[0]!) : (Series)args[0]!;
        if (method == "RetrieveItem")
        {
            if (item == race && ++readsOfRace == 2) SetImage(item, uploaded);
            return item;
        }
        if (method != "UpdateImagesAsync") throw new NotSupportedException(method);
        persisted.Add(item.Id);
        return Task.CompletedTask;
    });
    var provider = InterfaceStub.For<IProviderManager>((method, args) =>
    {
        if (method != "SaveImage") throw new NotSupportedException(method);
        Check(args[1] is MemoryStream bytes && bytes.ToArray().SequenceEqual(png), "Invalid saved bytes");
        Check((string)args[2]! == "image/png" && (ImageType)args[3]! == ImageType.Primary, "Wrong save overload");
        var row = (Series)args[0]!;
        saved.Add(row.Id);
        SetImage(row, uploaded);
        return Task.CompletedTask;
    });
    var paths = InterfaceStub.For<IApplicationPaths>((_, _) => dataPath);
    var task = new RepairSeriesArtworkTask(library, provider, paths, new SeriesArtworkClient(http, processor),
        new GelatoCache(new ItemWriteCounter(), NullLogger<GelatoCache>.Instance), new ItemEditLocks(),
        NullLogger<RepairSeriesArtworkTask>.Instance);
    await task.ExecuteAsync(new Progress<double>(), default);
    Check(saved.SequenceEqual([ended.Id, dead.Id]) && persisted.SequenceEqual(saved), "Incorrect first-pass repairs");
    Check(healthy.GetImageInfo(ImageType.Primary, 0)?.Path == healthyPath && new FileInfo(healthyPath).Length == 0,
        "Healthy lazy image replaced");
    var livePaths = requests.Where(uri => uri.Host == "live.metahub.space").Select(uri => uri.AbsolutePath);
    Check(livePaths.SequenceEqual(new[] { dead, healthy, secondHop, found }
        .Select(item => $"/poster/small/{item.ProviderIds["Imdb"]}/img")),
        "Trusted poster redirect targets differed from the four allowed single hops");
    Check(decodeFailures == 1, "Corrupt candidate did not reach pixel validation");
    Check(!requests.Any(uri => uri.Host.EndsWith(".invalid") || uri.AbsolutePath.Contains("wrong-")),
        "Followed unsafe redirect or requested conflicting art");
    Check(!requests.Any(uri => new[] { 4, 5, 6, 8 }.Any(n => uri.ToString().Contains($"tt{n:D7}"))),
        "Requested art for a protected item");
    phase++;
    await task.ExecuteAsync(new Progress<double>(), default);
    Check(saved.SequenceEqual([ended.Id, dead.Id, retry.Id]) && persisted.SequenceEqual(saved), "Retry or idempotence failed");
}

sealed class Responses(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(respond(request.RequestUri!));
}

public class InterfaceStub : DispatchProxy
{
    private Func<string, object?[], object?>? _call;
    public static T For<T>(Func<string, object?[], object?> call) where T : class
    {
        var instance = Create<T, InterfaceStub>();
        ((InterfaceStub)(object)instance)._call = call;
        return instance;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args) => _call!(method!.Name, args!);
}
