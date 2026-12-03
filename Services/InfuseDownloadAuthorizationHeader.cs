using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Gelato.Services;

internal sealed class InfuseDownloadAuthorizationHeader : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> configure)
    {
        return app =>
        {
            app.Use((context, next) =>
            {
                var request = context.Request;
                var headers = request.Headers;
                // Jellyfin 12 reads MediaBrowser credentials from Authorization. Normalize the
                // Infuse download header before Jellyfin authenticates and checks access.
                if (
                    HttpMethods.IsGet(request.Method)
                    && !headers.ContainsKey("Authorization")
                    && headers.TryGetValue("X-Emby-Authorization", out var legacy)
                    && legacy.Count == 1
                    && legacy[0]?.StartsWith("MediaBrowser ", StringComparison.OrdinalIgnoreCase) == true
                    && headers.UserAgent.Count == 1
                    && headers.UserAgent[0]?.StartsWith("Infuse-Download/", StringComparison.OrdinalIgnoreCase) == true
                    && IsVideoStream(request.Path)
                    && request.Query.TryGetValue("Static", out var staticValue)
                    && staticValue.Count == 1
                    && bool.TryParse(staticValue[0], out var isStatic)
                    && isStatic
                )
                {
                    headers.Authorization = legacy;
                }

                return next(context);
            });

            configure(app);
        };
    }

    private static bool IsVideoStream(PathString path)
    {
        if (!path.StartsWithSegments("/Videos", out var route) || route.Value is not { } routeValue)
            return false;

        var segments = routeValue.Split('/');
        return segments.Length == 3
            && Guid.TryParse(segments[1], out _)
            && (segments[2].Equals("stream", StringComparison.OrdinalIgnoreCase)
                || (segments[2].Length > "stream.".Length
                    && segments[2].StartsWith("stream.", StringComparison.OrdinalIgnoreCase)));
    }
}
