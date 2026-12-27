using System.Reflection;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Captures media source id for playback request and save it for later reuse.
/// Looks for both "MediaSourceId" and "RouteMediaSourceId", stores as "MediaSourceId".
/// Remembers whose play session a playback info answer starts.
/// </summary>
public sealed class PlaybackInfoFilter(GelatoManager manager) : IAsyncActionFilter, IOrderedFilter
{
    public int Order { get; init; } = 3;

    private const string ItemsKey = "MediaSourceId";

    /// <summary>
    /// Where the request keeps the movie/episode and the user its playback info answer is for.
    /// </summary>
    public const string OfferedKey = "GelatoOffered";

    private static readonly string[] InputKeys = ["MediaSourceId", "RouteMediaSourceId"];

    public async Task OnActionExecutionAsync(
        ActionExecutingContext ctx,
        ActionExecutionDelegate next
    )
    {
        if (ctx.ActionDescriptor is ControllerActionDescriptor cad)
            ctx.HttpContext.Items["actionName"] = cad.ActionName;

        if (
            !ctx.HttpContext.Items.ContainsKey(ItemsKey)
            && (
                TryFromArgs(ctx.ActionArguments, out var id)
                || TryFromRoute(ctx, out id)
                || TryFromQuery(ctx.HttpContext.Request, out id)
            )
        )
        {
            if (!string.IsNullOrWhiteSpace(id))
                ctx.HttpContext.Items[ItemsKey] = id;
        }

        var answer = await next();

        // Jellyfin makes the play session after the sources were asked for.
        if (
            answer.Result
                is ObjectResult { Value: PlaybackInfoResponse { PlaySessionId: { } playSessionId } }
            && ctx.HttpContext.Items.TryGetValue(OfferedKey, out var offered)
            && offered is (Guid itemId, Guid userId)
        )
        {
            manager.SetPlaySession(itemId, userId, playSessionId);
        }
    }

    private static bool TryFromArgs(IDictionary<string, object?> args, out string? id)
    {
        foreach (var kv in args)
        {
            if (kv.Value is null)
                continue;

            foreach (var key in InputKeys)
            {
                if (
                    kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                    && kv.Value is string s
                    && !string.IsNullOrWhiteSpace(s)
                )
                {
                    id = s;
                    return true;
                }
            }
        }

        foreach (var kv in args)
        {
            var v = kv.Value;
            if (v is null)
                continue;

            var type = v.GetType();
            foreach (var key in InputKeys)
            {
                var prop = type.GetProperty(
                    key,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase
                );
                if (prop?.GetValue(v) is string s && !string.IsNullOrWhiteSpace(s))
                {
                    id = s;
                    return true;
                }
            }
        }

        id = null;
        return false;
    }

    private static bool TryFromRoute(ActionExecutingContext ctx, out string? id)
    {
        foreach (var key in InputKeys)
        {
            if (
                ctx.RouteData.Values.TryGetValue(key, out var val)
                && val is string s
                && !string.IsNullOrWhiteSpace(s)
            )
            {
                id = s;
                return true;
            }
        }

        id = null;
        return false;
    }

    private static bool TryFromQuery(HttpRequest req, out string? id)
    {
        foreach (var key in InputKeys)
        {
            var val = req.Query[key];
            if (!string.IsNullOrWhiteSpace(val))
            {
                id = val.ToString();
                return true;
            }
        }

        id = null;
        return false;
    }
}
