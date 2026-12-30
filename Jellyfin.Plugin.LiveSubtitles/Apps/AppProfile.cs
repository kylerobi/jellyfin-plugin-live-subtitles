using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// When an app asks how to play something, this tells Jellyfin that the app takes Live Subtitles as text, if it does. Jellyfin
/// then sends the video as it is, in pieces, with the text next to it.
/// </summary>
public sealed class AppProfile : IAsyncActionFilter
{
    /// <summary>
    /// The apps whose code shows that they play text that is still being made. Others that know such subtitles ("Hls" in their
    /// profile) can't be trusted to: Swiftfin doesn't turn them on, for example.
    /// </summary>
    private static readonly string[] TakeText = ["Jellyfin for Android TV", "Jellyfin Android TV"];

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var asked = Plugin.Instance?.Configuration.Apps == true && context.HttpContext.Request.Path.Value is { } path
            && (path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/LiveStreams/Open", StringComparison.OrdinalIgnoreCase))
            && Prepare(context);
        var done = await next().ConfigureAwait(false);
        if (asked && done.Result is ObjectResult { Value: { } answer })
        {
            foreach (var source in answer is PlaybackInfoResponse info ? info.MediaSources ?? [] : answer is LiveStreamResponse { MediaSource: { } one } ? [one] : [])
            {
                Finish(source);
            }
        }
    }

    private static bool Prepare(ActionExecutingContext context)
    {
        var app = context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value;
        if (app is null || !TakeText.Any(t => app.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        foreach (var body in context.ActionArguments.Values)
        {
            if (body?.GetType().GetProperty("DeviceProfile")?.GetValue(body) is not DeviceProfile profile
                || body.GetType().GetProperty("AlwaysBurnInSubtitleWhenTranscoding")?.GetValue(body) is true
                || context.ActionArguments.TryGetValue("alwaysBurnInSubtitleWhenTranscoding", out var always) && always is true
                || !profile.SubtitleProfiles.Any(s => s.Method == SubtitleDeliveryMethod.Hls)
                || !profile.TranscodingProfiles.Any(t => t.Type == DlnaProfileType.Video && t.Protocol == MediaStreamProtocol.hls))
            {
                continue;
            }

            profile.SubtitleProfiles = [.. profile.SubtitleProfiles, new SubtitleProfile { Format = AppTrack.TextCodec, Method = SubtitleDeliveryMethod.Hls }];
            AppText.Want(context.HttpContext);
            return true;
        }

        return false;
    }

    /// <summary>The track is only among the ones the video comes with when it was chosen. Otherwise the app has to ask again.</summary>
    private static void Finish(MediaSourceInfo source)
    {
        if (source.MediaStreams?.FirstOrDefault(AppTrack.Is) is not { } track || track.Codec != AppTrack.TextCodec)
        {
            return;
        }

        track.Codec = "webvtt";
        if (source.TranscodingUrl?.Contains("SubtitleMethod=Hls", StringComparison.OrdinalIgnoreCase) != true || source.DefaultSubtitleStreamIndex != track.Index)
        {
            track.DeliveryMethod = SubtitleDeliveryMethod.Encode;
        }
    }
}
