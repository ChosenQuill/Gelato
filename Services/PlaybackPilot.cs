using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Gelato.Services;

internal static class PlaybackPilot
{
    internal static bool IsOwner(ClaimsPrincipal principal, Guid owner) =>
        owner != Guid.Empty && principal.Identities.ToArray() is [{ IsAuthenticated: true } identity]
        && identity.FindAll("Jellyfin-IsApiKey").ToArray() is [var key]
        && bool.TryParse(key.Value, out var apiKey) && !apiKey
        && identity.FindAll("Jellyfin-UserId").ToArray() is [var user]
        && Guid.TryParse(user.Value, out var id) && id == owner;

    // Only pairs reviewed for edition and playback compatibility. The Git-managed
    // list contains SHA-256 digests instead of publishing private Jellyfin IDs.
    internal static bool Enrolled(string? pairs, Guid original, Guid file)
    {
        if (string.IsNullOrWhiteSpace(pairs))
            return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var digest in pairs.Split(',', StringSplitOptions.TrimEntries))
        {
            if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit) || !seen.Add(digest))
                return false;
        }
        var pair = Encoding.ASCII.GetBytes($"{original:N}:{file:N}");
        return seen.Contains(Convert.ToHexString(SHA256.HashData(pair)));
    }

    private static readonly string[] Providers = ["Imdb", "Tmdb", "Tvdb"];
    internal static Dictionary<string, string> ProviderKeys(BaseItem item)
    {
        var keys = new Dictionary<string, string>();
        foreach (var provider in Providers)
        {
            if (item.GetProviderId(provider) is not { Length: > 0 } id)
                continue;
            var digits = id.AsSpan();
            if (provider == "Imdb")
            {
                if (!id.StartsWith("tt", StringComparison.Ordinal) || id.Length < 9)
                    return [];
                digits = digits[2..];
            }
            if (digits.ContainsAnyExceptInRange('0', '9') || !digits.ContainsAnyExcept('0'))
                return [];
            keys[provider] = id;
        }
        return keys;
    }

    private static bool SameIdentity(BaseItem a, BaseItem b)
    {
        var left = ProviderKeys(a);
        var right = ProviderKeys(b);
        return left.Any(pair => right.Contains(pair))
            && left.All(pair => !right.TryGetValue(pair.Key, out var id) || pair.Value == id);
    }

    internal static string? Rejection(Video original, Video file, Func<Guid, Series?> series)
    {
        if (original.GetType() != file.GetType() || !SameIdentity(original, file))
            return "IdentityConflict";
        if (file.PrimaryVersionId != null || file.AdditionalParts.Length != 0
            || file.LocalAlternateVersions.Length != 0 || file.LinkedAlternateVersions.Length != 0)
            return "Ambiguous";
        if (file.IsVirtualItem || file.HasStremioId() || file.IsPlaceHolder || file.IsShortcut
            || string.IsNullOrEmpty(file.Path) || !Path.IsPathFullyQualified(file.Path)
            || file.Width <= 0 || file.Height <= 0 || file.RunTimeTicks is not > 0
            || string.IsNullOrWhiteSpace(file.Container))
            return "Unprepared";

        if (original is Movie)
            return original.ProductionYear != null && original.ProductionYear != file.ProductionYear
                ? "YearConflict" : null;

        if (original is not Episode a || file is not Episode b
            || a.ParentIndexNumber is not > 0 || a.IndexNumber is not > 0
            || a.ParentIndexNumber != b.ParentIndexNumber || a.IndexNumber != b.IndexNumber
            || a.IndexNumberEnd != null || b.IndexNumberEnd != null)
            return "EpisodeOrder";
        if (series(a.SeriesId) is not { } first || series(b.SeriesId) is not { } second
            || !SameIdentity(first, second)
            || a.GetProviderId("Imdb") is { } imdb && imdb == first.GetProviderId("Imdb"))
            return "SeriesConflict";
        static bool Aired(Series s) => string.IsNullOrEmpty(s.DisplayOrder)
            || string.Equals(s.DisplayOrder, "aired", StringComparison.OrdinalIgnoreCase);
        return Aired(first) && Aired(second) ? null : "EpisodeOrder";
    }

    // Opening FUSE can block in the kernel. Bound both the caller's wait and outstanding
    // reads, retaining the permit until the underlying operation actually finishes.
    private static readonly SemaphoreSlim Opens = new(2, 2);
    internal static async Task<bool> Readable(string path, CancellationToken ct)
    {
        if (!Opens.Wait(0, ct))
            return false;
        var read = Task.Run(() =>
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                return stream.ReadByte() >= 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                Opens.Release();
            }
        });
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
