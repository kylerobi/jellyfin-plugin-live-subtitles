using System.Reflection;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// Lists "Live Subtitles" as one more subtitle track for apps with a player of their own (TV apps, mostly), which
/// <c>client.js</c> can't reach. It's listed as a kind that no app can draw itself, so Jellyfin draws it into the picture:
/// <see cref="Pictures"/> hands it the words while the video is being converted.
/// </summary>
public static class AppTrack
{
    /// <summary>The path that Jellyfin puts in ffmpeg's command. There's no such file.</summary>
    public const string Path = "/live-subtitles-from-the-sound.sup";

    /// <summary>What it's called for apps that get text. Jellyfin doesn't know it, so only the way in <see cref="AppText"/> fits it.</summary>
    public const string TextCodec = "livevtt";

    private const string Title = "Live Subtitles (may be inaccurate)";
    private const string Codec = "dvbsub";
    private static readonly MethodInfo Clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>Apps that show the server's own web page, where <c>client.js</c> offers them without converting the video.</summary>
    private static readonly string[] WithWebPage = ["Jellyfin Web", "Jellyfin Android", "Jellyfin iOS", "Jellyfin Media Player", "Jellyfin Desktop"];

    public static bool Is(MediaStream? stream) => stream is { Type: MediaStreamType.Subtitle, IsExternal: true, Path: Path };

    /// <summary>Passes on calls to Jellyfin's media sources, and adds the track to what comes back.</summary>
    public static object? Call(IServiceProvider services, IMediaSourceManager inner, MethodInfo method, object?[] arguments)
    {
        var answer = Wrapped<IMediaSourceManager>.Pass(inner, method, arguments);
        if (answer is null || Plugin.Instance?.Configuration.Apps != true || !SpeechEngine.Supported)
        {
            return answer;
        }

        var context = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (context is null)
        {
            return answer; // Jellyfin itself, such as a library scan
        }

        return method.Name switch
        {
            nameof(IMediaSourceManager.GetStaticMediaSources) when answer is IReadOnlyList<MediaSourceInfo> list && Offer(context) => AddToAll(context, list),
            nameof(IMediaSourceManager.GetPlaybackMediaSources) when answer is Task<IReadOnlyList<MediaSourceInfo>> list && Offer(context) => AddToAllAsync(context, list),
            nameof(IMediaSourceManager.GetMediaSource) or nameof(IMediaSourceManager.GetLiveStream) when answer is Task<MediaSourceInfo> one && Offer(context) => AddAsync(context, one),
            nameof(IMediaSourceManager.GetLiveStreamWithDirectStreamProvider) when answer is Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> pair && Offer(context) => AddAsync(context, pair),
            nameof(IMediaSourceManager.OpenLiveStream) when answer is Task<LiveStreamResponse> opened && Offer(context) => AddAsync(context, opened),
            nameof(IMediaSourceManager.OpenLiveStreamInternal) when answer is Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> opened && Offer(context) => AddAsync(context, opened),
            _ => answer
        };
    }

    /// <summary>Whether this app needs the track. Requests for the video itself always get it: the app chose it, or it does nothing.</summary>
    private static bool Offer(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (path.Contains("/videos/", StringComparison.OrdinalIgnoreCase))
        {
            return !path.Contains("/subtitles/", StringComparison.OrdinalIgnoreCase);
        }

        var app = context.User.FindFirst("Jellyfin-Client")?.Value;
        return !string.IsNullOrEmpty(app) && !WithWebPage.Contains(app, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<MediaSourceInfo> AddToAll(HttpContext context, IReadOnlyList<MediaSourceInfo> sources) => sources.Select(s => Add(s, context)).ToArray();

    private static async Task<IReadOnlyList<MediaSourceInfo>> AddToAllAsync(HttpContext context, Task<IReadOnlyList<MediaSourceInfo>> sources) => AddToAll(context, await sources.ConfigureAwait(false));

    private static async Task<MediaSourceInfo> AddAsync(HttpContext context, Task<MediaSourceInfo> source) => Add(await source.ConfigureAwait(false), context);

    private static async Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> AddAsync(HttpContext context, Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> found)
    {
        var (source, provider) = await found.ConfigureAwait(false);
        return Tuple.Create(Add(source, context), provider);
    }

    private static async Task<LiveStreamResponse> AddAsync(HttpContext context, Task<LiveStreamResponse> opened)
    {
        return new LiveStreamResponse(Add((await opened.ConfigureAwait(false)).MediaSource, context));
    }

    private static async Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> AddAsync(HttpContext context, Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> opened)
    {
        var (response, provider) = await opened.ConfigureAwait(false);
        return Tuple.Create(new LiveStreamResponse(Add(response.MediaSource, context)), provider);
    }

    /// <summary>A copy with the track added, or the same when it can't have it. Jellyfin keeps some of these, so they aren't changed.</summary>
    private static MediaSourceInfo Add(MediaSourceInfo source, HttpContext context)
    {
        var settings = Plugin.Instance?.Configuration;
        if (source?.MediaStreams is not { } streams || !source.SupportsTranscoding || streams.Any(Is))
        {
            return source!;
        }

        var live = source.IsInfiniteStream || !string.IsNullOrEmpty(source.LiveStreamId);
        var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video is null || !streams.Any(s => s.Type == MediaStreamType.Audio && !s.IsExternal)
            || (live
                ? settings?.LiveTv != true || string.IsNullOrEmpty(source.LiveStreamId)
                : settings?.Videos != true || source.Protocol != MediaProtocol.File || source.VideoType is not (null or VideoType.VideoFile) || source.RunTimeTicks is not > 0))
        {
            return source;
        }

        var (width, height) = Size(video.Width ?? 0, video.Height ?? 0);
        var index = streams.Max(s => s.Index) + 1;
        var text = AppText.Wanted(context, index);
        var copy = (MediaSourceInfo)Clone.Invoke(source, null)!;
        copy.MediaStreams =
        [
            // An app that gets them as text counts the subtitles in the playlist, so there they have to be the only ones.
            .. text && AppText.IsPlaylist(context.Request.Path) ? streams.Where(s => s.Type != MediaStreamType.Subtitle) : streams,
            new MediaStream
            {
                Type = MediaStreamType.Subtitle,
                Index = index,
                Codec = text ? TextCodec : Codec,
                Title = Title,
                LocalizedUndefined = Title, // or its name in apps ends in "Und - External"
                LocalizedExternal = Title,
                Path = Path,
                IsExternal = true,
                SupportsExternalStream = false,
                Width = width,
                Height = height
            }
        ];
        return copy;
    }

    /// <summary>The size to draw at: the shape of the video, so nothing is cut off or stretched, and no larger than needed for sharp letters.</summary>
    internal static (int Width, int Height) Size(int width, int height)
    {
        if (width < 16 || height < 16)
        {
            return (1920, 1080);
        }

        var scale = Math.Min(1920.0 / width, 1080.0 / height);
        return (Math.Max(16, (int)Math.Round(width * scale / 2) * 2), Math.Max(16, (int)Math.Round(height * scale / 2) * 2));
    }
}
