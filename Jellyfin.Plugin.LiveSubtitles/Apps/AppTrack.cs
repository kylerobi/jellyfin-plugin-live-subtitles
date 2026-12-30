using System.Globalization;
using System.Reflection;
using Jellyfin.Plugin.LiveSubtitles.Listening;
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

    /// <summary>The path of the one that is made when an app loads it. There's no such file.</summary>
    private const string FilePath = "/live-subtitles-from-the-sound.srt";

    private const string Codec = "dvbsub";
    private static readonly MethodInfo Clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>Apps that show the server's own web page, where <c>client.js</c> offers them without converting the video.</summary>
    private static readonly string[] WithWebPage = ["Jellyfin Web", "Jellyfin Android", "Jellyfin iOS", "Jellyfin Media Player", "Jellyfin Desktop"];

    private const string AudioKey = "live-subtitles-audio";
    private const string NoFileKey = "live-subtitles-no-file";

    /// <summary>Remembers which sound a request is about, when that isn't in its address.</summary>
    public static void Asked(HttpContext context, int audio) => context.Items[AudioKey] = audio;

    /// <summary>Marks a request of an app that shouldn't get a subtitle file.</summary>
    public static void NoFile(HttpContext context) => context.Items[NoFileKey] = true;

    public static bool Is(MediaStream? stream) => stream is { Type: MediaStreamType.Subtitle, IsExternal: true, Path: Path or FilePath };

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
            return true;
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
        if (source?.MediaStreams is not { } streams || streams.Any(Is))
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

        var index = streams.Max(s => s.Index) + 1;
        var files = context.RequestServices.GetRequiredService<AppFile>();
        var byFile = files.Loads(context) && !context.Items.ContainsKey(NoFileKey) && !IsVideo(context.Request.Path);
        var user = Wanted.UserOf(context.User);
        var choice = context.RequestServices.GetRequiredService<Wanted>().For(user, source, Chosen(context, source));
        if ((byFile && live) || (!live && !IsVideo(context.Request.Path) && !choice.Offer))
        {
            return source; // a channel has no file, and real subtitles are better
        }

        var copy = (MediaSourceInfo)Clone.Invoke(source, null)!;
        if (!live && !context.Items.ContainsKey(NoFileKey) && Whole(context, source, index, user) is { } file)
        {
            // Everything was heard before, so it's a subtitle file like any other: apps can show it without converting the video.
            files.Told(context, source.Id, index, Chosen(context, source));
            copy.MediaStreams = [.. streams, AsFile(files.Loads(context) ? MadeTitle(choice) : Title(choice), file, index)];
            return copy;
        }

        // An app that only takes a file gets one that is made when it's asked for.
        if (byFile)
        {
            files.Told(context, source.Id, index, Chosen(context, source));
            var takes = choice.Into is not null ? "translated, takes several minutes" : source.RunTimeTicks < TimeSpan.TicksPerMinute * 45 ? "takes a minute" : "takes a few minutes";
            copy.MediaStreams = [.. streams, AsFile($"Make {((choice.Into ?? choice.Spoken) is { } name ? name + " " : string.Empty)}subtitles from the sound ({takes})", FilePath, index)];
            return copy;
        }

        if (!source.SupportsTranscoding || IsForFile(context.Request.Path))
        {
            return source;
        }

        var (width, height) = Size(video.Width ?? 0, video.Height ?? 0);
        var title = Title(choice);
        var text = AppText.Wanted(context, index);
        if (!live && !text)
        {
            files.Told(context, source.Id, index, Chosen(context, source));
        }

        copy.MediaStreams =
        [
            // An app that gets them as text counts the subtitles in the playlist, so there they have to be the only ones.
            .. text && AppText.IsPlaylist(context.Request.Path) ? streams.Where(s => s.Type != MediaStreamType.Subtitle) : streams,
            new MediaStream
            {
                Type = MediaStreamType.Subtitle,
                Index = index,
                Codec = text ? TextCodec : Codec,
                Title = title,
                LocalizedUndefined = title, // or its name in apps ends in "Und - External"
                LocalizedExternal = title,
                Path = Path,
                IsExternal = true,
                SupportsExternalStream = false,
                Width = width,
                Height = height
            }
        ];
        return copy;
    }

    /// <summary>Its name. <c>client.js</c> recognizes it.</summary>
    private static string Title(Choice choice) => choice.Into is null ? "Live Subtitles (may be inaccurate)" : $"Live Subtitles in {choice.Into} (translated, may be inaccurate)";

    /// <summary>For apps that only take a file, where they aren't live.</summary>
    private static string MadeTitle(Choice choice) => choice.Into is not null ? $"{choice.Into} subtitles from the sound (translated, may be inaccurate)"
        : choice.Spoken is not null ? $"{choice.Spoken} subtitles from the sound (may be inaccurate)" : "Subtitles from the sound (may be inaccurate)";

    private static MediaStream AsFile(string title, string path, int index) => new()
    {
        Type = MediaStreamType.Subtitle,
        Index = index,
        Codec = "srt",
        Title = title,
        LocalizedUndefined = title,
        LocalizedExternal = title,
        Path = path,
        IsExternal = true,
        SupportsExternalStream = true
    };

    private static bool IsVideo(PathString path) => path.Value?.Contains("/videos/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether Jellyfin is asked for the words of a subtitle file.</summary>
    private static bool IsForFile(PathString path)
        => path.Value is { } value && value.Contains("/videos/", StringComparison.OrdinalIgnoreCase) && value.Contains("/subtitles/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The subtitle file, when all of the video was heard before. A request for the file doesn't say which sound is playing, so
    /// only the video's main sound has one.
    /// </summary>
    private static string? Whole(HttpContext context, MediaSourceInfo source, int index, Guid? user)
    {
        var voices = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var main = voices.FirstOrDefault(s => s.IsDefault) ?? voices[0];
        if (!IsForFile(context.Request.Path))
        {
            if (Chosen(context, source) is { } number && number != main.Index && voices.Any(v => v.Index == number))
            {
                return null;
            }
        }

        return context.RequestServices.GetRequiredService<KeptStore>().Finished(
            source.Path,
            Listener.IndexInFile(source, main),
            context.RequestServices.GetRequiredService<Listener>().Code(main.Language),
            context.RequestServices.GetRequiredService<AppFile>().LanguageFor(source.Id, index, user));
    }

    /// <summary>The sound that the app plays, as far as it said so.</summary>
    private static int? Chosen(HttpContext context, MediaSourceInfo source)
        => int.TryParse(context.Request.Query["AudioStreamIndex"], CultureInfo.InvariantCulture, out var asked) ? asked
            : context.Items.TryGetValue(AudioKey, out var noted) ? noted as int? : source.DefaultAudioStreamIndex;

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
