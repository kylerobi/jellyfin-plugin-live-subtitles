using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// Live Subtitles as text, for apps that can take them in pieces (HLS). The video isn't converted: Jellyfin sends it as it is,
/// and the app asks for the words of a few seconds at a time. An answer waits until those words are there.
/// </summary>
public sealed partial class AppText(Listener listener, AudioReader reader, IMediaSourceManager sources, ILibraryManager library, ITranscodeManager transcodes, Wanted wanted, ILogger<AppText> logger)
{
    /// <summary>The length of a piece of a movie or show, in seconds.</summary>
    private const int Piece = 6;

    /// <summary>What Jellyfin puts at 0 in the pieces of a movie or show, by the clock of the stream (90 kHz).</summary>
    private const long Zero = 900000;

    private const string Key = "live-subtitles-as-text";
    private readonly ConcurrentDictionary<string, Playing> _playing = new();

    [GeneratedRegex(@"/videos/[^/]+/(?<source>[^/]+)/subtitles/(?<track>\d+)/(?<file>subtitles\.m3u8|live-\d+\.vtt)$", RegexOptions.IgnoreCase)]
    private static partial Regex Asked();

    /// <summary>What one app is playing with these subtitles.</summary>
    private sealed class Playing
    {
        public required string Device { get; init; }

        public required string Session { get; init; }

        public required Guid Item { get; init; }

        public required string Source { get; init; }

        public required int Track { get; init; }

        public required int? Audio { get; init; }

        public required bool Live { get; init; }

        public long Used { get; set; } = Stopwatch.GetTimestamp();

        public SemaphoreSlim One { get; } = new(1, 1);

        public Viewer? Viewer { get; set; }

        public LiveSound? Sound { get; set; }

        public double Length { get; set; }

        /// <summary>Where the warning, or why there are none, is shown.</summary>
        public double? WarnedAt { get; set; }

        public double? MessageAt { get; set; }

        public int Late { get; set; }
    }

    /// <summary>Marks a request of an app that takes text.</summary>
    public static void Want(HttpContext context) => context.Items[Key] = true;

    /// <summary>Whether the track should be text in this request.</summary>
    /// <param name="context">The request.</param>
    /// <param name="track">The number of our track.</param>
    public static bool Wanted(HttpContext context, int track)
    {
        if (!Marked(context) && AsksText(context.Request) && context.Request.Query["SubtitleStreamIndex"] == track.ToString(CultureInfo.InvariantCulture))
        {
            Want(context);
        }

        return Marked(context);
    }

    private static bool Marked(HttpContext context) => context.Items.ContainsKey(Key);

    private static bool AsksText(HttpRequest request)
        => request.Path.Value?.Contains("/videos/", StringComparison.OrdinalIgnoreCase) == true && string.Equals(request.Query["SubtitleMethod"], "Hls", StringComparison.OrdinalIgnoreCase);

    public static bool IsPlaylist(PathString path) => path.Value?.EndsWith("/master.m3u8", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Handles the requests around the text, before Jellyfin sees them. False when it's something else.</summary>
    public async Task<bool> InvokeAsync(HttpContext context, Func<Task> next)
    {
        if (IsPlaylist(context.Request.Path) && AsksText(context.Request) && Plugin.Instance?.Configuration.Apps == true)
        {
            await PlaylistAsync(context, next).ConfigureAwait(false);
            return true;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        if (Asked().Match(path) is { Success: true } asked && _playing.Values.Any(p => p.Track.ToString(CultureInfo.InvariantCulture) == asked.Groups["track"].Value && p.Source == asked.Groups["source"].Value))
        {
            // The app has these addresses from the playlist, which Jellyfin made. The controller checks who it is.
            context.Request.Path = path[..asked.Index] + $"/LiveSubtitles/Text/{asked.Groups["source"].Value}/{asked.Groups["track"].Value}/{asked.Groups["file"].Value}";
        }

        return false;
    }

    /// <summary>Remembers what the app plays, and tidies up Jellyfin's playlist for it.</summary>
    private async Task PlaylistAsync(HttpContext context, Func<Task> next)
    {
        context.Request.Headers.Remove("Accept-Encoding");
        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        var query = context.Request.Query;
        var parts = context.Request.Path.Value!.Split('/');
        if (Marked(context) && context.Response.StatusCode == StatusCodes.Status200OK && Guid.TryParse(parts[^2], out var item)
            && int.TryParse(query["SubtitleStreamIndex"], CultureInfo.InvariantCulture, out var track) && query["DeviceId"].ToString() is { Length: > 0 } device)
        {
            foreach (var (key, old) in _playing.Where(p => Stopwatch.GetElapsedTime(p.Value.Used) > TimeSpan.FromHours(6)).ToList())
            {
                old.Viewer?.Stop.Cancel();
                _playing.TryRemove(key, out _);
            }

            var playing = new Playing
            {
                Device = device,
                Session = query["PlaySessionId"].ToString(),
                Item = item,
                Source = query["MediaSourceId"].ToString(),
                Track = track,
                Audio = int.TryParse(query["AudioStreamIndex"], CultureInfo.InvariantCulture, out var audio) ? audio : null,
                Live = query["LiveStreamId"].ToString().Length > 0
            };
            if (!_playing.TryGetValue(device, out var before) || before.Session != playing.Session || before.Audio != playing.Audio || before.Source != playing.Source)
            {
                before?.Viewer?.Stop.Cancel();
                _playing[device] = playing;
                logger.LogInformation("Sending Live Subtitles as text to {App}", context.User.FindFirst("Jellyfin-Client")?.Value ?? context.Request.Headers.UserAgent.ToString());
            }

            // Without this, Android's player adds an empty closed captions track of its own in front of ours.
            var text = Encoding.UTF8.GetString(bytes);
            bytes = Encoding.UTF8.GetBytes(StreamLine().Replace(text, m => m.Value.Contains("CLOSED-CAPTIONS", StringComparison.Ordinal) ? m.Value : m.Value + ",CLOSED-CAPTIONS=NONE"));
        }

        if (bytes.Length > 0)
        {
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    [GeneratedRegex(@"#EXT-X-STREAM-INF:[^\r\n]*")]
    private static partial Regex StreamLine();

    private Playing? Find(string? device, string source, int track)
    {
        if (device is null || !_playing.TryGetValue(device, out var playing) || playing.Source != source || playing.Track != track)
        {
            return null;
        }

        playing.Used = Stopwatch.GetTimestamp();
        return playing;
    }

    /// <summary>The list of pieces of text. Null when this app isn't playing with them.</summary>
    /// <param name="token">What the app signs its requests with. Players don't send it themselves.</param>
    public async Task<string?> ListAsync(string? device, Guid user, string source, int track, string token, CancellationToken cancellationToken)
    {
        if (Find(device, source, track) is not { } playing)
        {
            return null;
        }

        string Name(int number) => string.Create(CultureInfo.InvariantCulture, $"live-{number}.vtt?ApiKey={Uri.EscapeDataString(token)}");
        var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        if (playing.Live)
        {
            // The same pieces as the channel's own, so the app knows which belong together.
            if (await ChannelAsync(playing, cancellationToken).ConfigureAwait(false) is not { } sound)
            {
                return null;
            }

            sound.Refresh();
            var pieces = sound.Pieces;
            list.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{Math.Max(sound.Target, (int)Math.Ceiling(pieces.Select(p => p.Length).DefaultIfEmpty(1).Max()))}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n");
            for (var i = 0; i < pieces.Count; i++)
            {
                list.Append(CultureInfo.InvariantCulture, $"#EXTINF:{pieces[i].Length:0.000000},\n{Name(i)}\n");
            }

            return list.ToString();
        }

        if (await FileAsync(playing, user, cancellationToken).ConfigureAwait(false) is not { } file)
        {
            return null;
        }

        list.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{Piece}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        for (var i = 0; i * Piece < file.Length; i++)
        {
            list.Append(CultureInfo.InvariantCulture, $"#EXTINF:{Math.Min(Piece, file.Length - (i * Piece)):0.000},\n{Name(i)}\n");
        }

        return list.Append("#EXT-X-ENDLIST\n").ToString();
    }

    /// <summary>Whether there is such a piece for this app.</summary>
    public bool Has(string? device, string source, int track) => Find(device, source, track) is not null;

    /// <summary>Writes the words of one piece, as soon as they're there.</summary>
    public async Task WriteAsync(string? device, Guid user, string source, int track, int number, Stream output, CancellationToken cancellationToken)
    {
        // A sign of life while the app waits; what follows "WEBVTT " on the first line means nothing.
        async Task SayAsync(string text)
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        await SayAsync("WEBVTT ").ConfigureAwait(false);
        var playing = Find(device, source, track)!;
        double from = 0, to = 0;
        LiveSound? sound = null;
        if (playing.Live)
        {
            sound = await ChannelAsync(playing, cancellationToken).ConfigureAwait(false);
            sound?.Refresh();
            if (sound is not null && number < sound.Pieces.Count)
            {
                from = sound.Pieces[number].Start;
                to = from + sound.Pieces[number].Length;
            }
        }
        else if (await FileAsync(playing, user, cancellationToken).ConfigureAwait(false) is { } file)
        {
            from = number * (double)Piece;
            to = Math.Min(from + Piece, file.Length);
        }

        var lines = new List<(Line Line, bool Top)>();
        if (to > from)
        {
            var viewer = await ViewerAsync(playing, user, sound, from, cancellationToken).ConfigureAwait(false);
            if (viewer is not null)
            {
                lines = await LinesAsync(playing, viewer, from, to, () => SayAsync("."), cancellationToken).ConfigureAwait(false);
            }
        }

        var clock = sound is null ? Zero : (long)Math.Round((sound.Clock ?? 0) * 90000) & 0x1FFFFFFFF;
        var made = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"\nX-TIMESTAMP-MAP=MPEGTS:{clock},LOCAL:00:00:00.000\n\n"));
        foreach (var (line, top) in lines)
        {
            made.Append(CultureInfo.InvariantCulture, $"{Time(line.Start)} --> {Time(line.End)}{(top ? " line:5%" : string.Empty)}\n{line.Text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal)}\n\n");
        }

        await SayAsync(made.ToString()).ConfigureAwait(false);
    }

    private static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    /// <summary>Waits until everything between two times has been listened to.</summary>
    private async Task<List<(Line Line, bool Top)>> LinesAsync(Playing playing, Viewer viewer, double from, double to, Func<Task> alive, CancellationToken cancellationToken)
    {
        var began = Stopwatch.GetTimestamp();
        var said = 0;
        while (!viewer.Over && viewer.HeardFrom(from) < to)
        {
            viewer.Tell(from, true);
            var waited = Stopwatch.GetElapsedTime(began).TotalSeconds;
            if (viewer.Message is not null ? waited > 5 : waited > (playing.Late > 0 || viewer.State == "running" ? 12 : 30))
            {
                if (viewer.Message is null && ++playing.Late >= 3)
                {
                    logger.LogInformation("Stopped making Live Subtitles for an app: this server is too busy to keep up");
                    viewer.End("unavailable", Listener.Unavailable(playing.Live));
                    await viewer.Stop.CancelAsync().ConfigureAwait(false);
                }

                break;
            }

            if (waited > said * 2)
            {
                said++;
                await alive().ConfigureAwait(false);
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        var lines = new List<(Line Line, bool Top)>();
        void Add(double start, double end, string text, bool top)
        {
            // A line that goes on in the next piece is in both, each with its own part of the time, so it's never shown twice.
            if (Math.Max(start, from) < Math.Min(end, to) - 0.01)
            {
                lines.Add((new Line(Math.Max(start, from), Math.Min(end, to), text), top));
            }
        }

        if (!playing.Live && (playing.WarnedAt ??= from) is var warned)
        {
            Add(warned, warned + 8, Pictures.Warning, true);
        }

        var heard = viewer.Between(from, to).OrderBy(l => l.Start).ToList();
        if (heard.Count > 0)
        {
            playing.Late = 0;
        }

        for (var i = 0; i < heard.Count; i++)
        {
            Add(heard[i].Start, i + 1 < heard.Count ? Math.Min(heard[i].End, heard[i + 1].Start) : heard[i].End, heard[i].Text, false);
        }

        if (heard.Count == 0 && viewer.Message is { } message && (!viewer.Over || (playing.MessageAt ??= from) is var at && from < at + 8 && to > at))
        {
            Add(from, to, message, false);
        }

        return lines;
    }

    /// <summary>What listens for this app. It stops when the app hasn't asked for a while, and starts again when it does.</summary>
    private async Task<Viewer?> ViewerAsync(Playing playing, Guid user, LiveSound? sound, double at, CancellationToken cancellationToken)
    {
        await playing.One.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (playing.Viewer is { } viewer && viewer.State != "ended")
            {
                return viewer;
            }

            if (sound is not null)
            {
                return playing.Viewer = listener.Start($"app/{playing.Device}", sound, null, at, wanted.Language(user), true);
            }

            return await FileAsync(playing, user, cancellationToken).ConfigureAwait(false) is { } file && listener.SoundOf(file.Source, playing.Audio) is { } found
                ? playing.Viewer = listener.Start($"app/{playing.Device}", found.Sound, found.Language, at, wanted.Language(user), true)
                : null;
        }
        finally
        {
            playing.One.Release();
        }
    }

    private async Task<(MediaSourceInfo Source, double Length)?> FileAsync(Playing playing, Guid user, CancellationToken cancellationToken)
    {
        if (library.GetItemById<Video>(playing.Item, user) is not { } video)
        {
            return null;
        }

        var source = await sources.GetMediaSource(video, playing.Source, null, false, cancellationToken).ConfigureAwait(false);
        return source?.RunTimeTicks is > 0 and { } ticks ? (source, ticks / (double)TimeSpan.TicksPerSecond) : null;
    }

    /// <summary>The channel as Jellyfin sends it to this app. The app can ask for the text before Jellyfin has started.</summary>
    private async Task<LiveSound?> ChannelAsync(Playing playing, CancellationToken cancellationToken)
    {
        for (var tries = 0; tries < 150; tries++)
        {
            if (transcodes.GetTranscodingJob(playing.Session) is { Type: TranscodingJobType.Hls, Path: not null, HasExited: false } job && job.DeviceId == playing.Device)
            {
                await playing.One.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (playing.Sound is null || playing.Sound.Ended)
                    {
                        playing.Sound = new LiveSound(reader, transcodes, job);
                    }
                }
                finally
                {
                    playing.One.Release();
                }

                playing.Sound.Refresh();
                if (playing.Sound.Pieces.Count > 0)
                {
                    return playing.Sound;
                }
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }
}
