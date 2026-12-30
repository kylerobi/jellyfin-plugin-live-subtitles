using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// For apps that play every video themselves and only ask the server for a subtitle file. When someone picks the track, all of
/// the video is listened to as fast as the server can, and the lines are sent as they're made: the app may show them already, or
/// wait for the end of the file.
/// </summary>
public sealed partial class AppFile(
    Listener listener,
    IMediaSourceManager sources,
    ILibraryManager library,
    ISessionManager sessions,
    Wanted wanted,
    IHostApplicationLifetime lifetime,
    ILogger<AppFile> logger)
{
    /// <summary>The apps seen to do this. Others are added when they ask for a file of the track that is drawn into the picture.</summary>
    private static readonly string[] Known = ["Neptune", "SenPlayer"];

    private static readonly TimeSpan LongestOffer = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<(string Source, int Track, string App), Offer> _offers = new();
    private readonly Dictionary<string, Making> _making = [];
    private readonly Lock _lock = new();
    private HashSet<string>? _learned;

    [GeneratedRegex(@"/videos/(?<item>[0-9a-f-]{32,36})/(?<source>[0-9a-f-]{32,36})/subtitles/(?<track>\d{1,4})/(\d+/)?stream\.(?<kind>srt|subrip|vtt|webvtt|dvbsub)$", RegexOptions.IgnoreCase)]
    private static partial Regex Asked();

    private static string LearnedFile => Path.Combine(Plugin.DataFolder, "apps-with-files.json");

    /// <summary>The track that an app was told about.</summary>
    /// <param name="App">Which app.</param>
    /// <param name="Audio">The sound it asked for, if it said so.</param>
    /// <param name="User">Who asked.</param>
    /// <param name="Since">When.</param>
    private sealed record Offer(string App, int? Audio, Guid? User, long Since);

    private sealed class Making
    {
        public required Viewer Viewer { get; init; }

        public required Guid Item { get; init; }

        public int Readers { get; set; }

        public long Used { get; set; } = Stopwatch.GetTimestamp();
    }

    /// <summary>What the app that asks is called, or null.</summary>
    private static string? AppOf(HttpContext context) => context.User.FindFirst("Jellyfin-Client")?.Value is { Length: > 0 } app ? app : null;

    /// <summary>Whether the app that asks loads subtitle files itself.</summary>
    public bool Loads(HttpContext context) => AppOf(context) is { } app && Loads(app);

    /// <summary>Remembers that this app was told about the track.</summary>
    public void Told(HttpContext context, string? source, int track, int? audio)
    {
        if (source is null || AppOf(context) is not { } app)
        {
            return;
        }

        if (_offers.Count > 5000)
        {
            foreach (var old in _offers.OrderBy(o => o.Value.Since).Take(2500).ToList())
            {
                _offers.TryRemove(old.Key, out _);
            }
        }

        // Jellyfin also looks these up when an app only reports how far it is.
        var key = (Plain(source), track, app);
        if (context.Request.Path.Value?.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase) == true || !_offers.ContainsKey(key))
        {
            _offers[key] = new Offer(app, audio, Wanted.UserOf(context.User), Stopwatch.GetTimestamp());
        }
    }

    /// <summary>The language to translate to for whoever asks. A request for a subtitle file doesn't say who that is, so then it's the one who was told about it.</summary>
    public string? LanguageFor(string source, int track, Guid? user)
    {
        if (user is null)
        {
            source = Plain(source);
            var playing = sessions.Sessions.Where(s => s.PlayState?.MediaSourceId is { } id && Plain(id) == source && s.UserId != Guid.Empty).ToList();
            var offer = _offers.Where(o => o.Key.Source == source && o.Key.Track == track).Select(o => o.Value).OrderByDescending(o => playing.Any(p => p.Client == o.App)).ThenByDescending(o => o.Since).FirstOrDefault();
            user = playing.FirstOrDefault(p => offer is null || p.Client == offer.App)?.UserId ?? offer?.User;
        }

        return wanted.Language(user);
    }

    /// <summary>Answers when an app asks for the file. False when it's about something else, which is for Jellyfin.</summary>
    public async Task<bool> InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.Contains("/subtitles/", StringComparison.OrdinalIgnoreCase)
            || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            || Asked().Match(path) is not { Success: true } asked
            || Plugin.Instance?.Configuration is not { Apps: true, Videos: true } || !SpeechEngine.Supported
            || !Guid.TryParse(asked.Groups["item"].Value, out var id))
        {
            return false;
        }

        var kind = asked.Groups["kind"].Value.ToLowerInvariant();
        var source = Plain(asked.Groups["source"].Value);
        var track = int.Parse(asked.Groups["track"].Value, CultureInfo.InvariantCulture);
        var watching = sessions.Sessions.Where(s => s.NowPlayingItem?.Id == id && !string.IsNullOrEmpty(s.Client)).ToList();
        if (Find(source, track, kind, watching) is not { } offer || library.GetItemById(id) is not Video video)
        {
            return false;
        }

        var version = sources.GetStaticMediaSources(video, false).FirstOrDefault(s => Plain(s.Id) == source && s.Protocol == MediaProtocol.File && !string.IsNullOrEmpty(s.Path));
        var session = watching.FirstOrDefault(s => s.Client == offer.App);
        if (version is null || listener.SoundOf(version, session?.PlayState?.AudioStreamIndex ?? offer.Audio, true) is not { } found)
        {
            return false;
        }

        var web = kind is "vtt" or "webvtt";
        var response = context.Response;
        response.ContentType = web ? "text/vtt; charset=utf-8" : "application/x-subrip; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no"; // or a proxy in between may hold back the lines
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return true;
        }

        var making = Take(video.Id, (FileSound)found.Sound, found.Language, wanted.Language(session is { UserId: var person } && person != Guid.Empty ? person : offer.User));
        try
        {
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var position = (session?.PlayState?.PositionTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
            await WriteAsync(making.Viewer, response, web, position, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            // The app doesn't wait any longer. The rest is still made while it plays the video, so it's there when picked again.
        }
        finally
        {
            lock (_lock)
            {
                making.Readers--;
                making.Used = Stopwatch.GetTimestamp();
            }
        }

        return true;
    }

    private static string Plain(string id) => id.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private bool Loads(string app)
    {
        lock (_lock)
        {
            return Known.Contains(app, StringComparer.OrdinalIgnoreCase) || Learned().Contains(app);
        }
    }

    /// <summary>The app that asks. The request itself doesn't say so: such an address needs no sign-in.</summary>
    private Offer? Find(string source, int track, string kind, List<SessionInfo> watching)
    {
        var offers = _offers.Where(o => o.Key.Source == source && o.Key.Track == track && Stopwatch.GetElapsedTime(o.Value.Since) < LongestOffer)
            .Select(o => o.Value).OrderByDescending(o => watching.Any(w => w.Client == o.App)).ThenByDescending(o => o.Since).ToList();
        if (offers.FirstOrDefault(o => Loads(o.App)) is { } known)
        {
            return known;
        }

        // An app that asks for a file of the kind that can't be one. Only once it plays: some load every track beforehand, and
        // then everything they play would be listened to.
        if (kind == "dvbsub" && offers.FirstOrDefault(o => watching.Any(w => w.Client == o.App) && Stopwatch.GetElapsedTime(o.Since) > TimeSpan.FromSeconds(5)) is { } other)
        {
            lock (_lock)
            {
                Learned().Add(other.App);
                try
                {
                    Directory.CreateDirectory(Plugin.DataFolder);
                    File.WriteAllText(LearnedFile, JsonSerializer.Serialize(Learned()));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Couldn't remember that {App} loads subtitle files", other.App);
                }
            }

            logger.LogInformation("{App} loads subtitle files itself, so it gets one from now on", other.App);
            return other;
        }

        // Jellyfin was restarted while the app was playing.
        if (offers.Count == 0 && watching.FirstOrDefault(w => Loads(w.Client)) is { } still
            && library.GetItemById(still.NowPlayingItem.Id) is Video video
            && sources.GetStaticMediaSources(video, false).FirstOrDefault(s => Plain(s.Id) == source)?.MediaStreams is { Count: > 0 } streams
            && track == streams.Where(s => !AppTrack.Is(s)).Max(s => s.Index) + (streams.Any(AppTrack.Is) ? 0 : 1))
        {
            return new Offer(still.Client, null, still.UserId, 0);
        }

        return null;
    }

    /// <summary>Call it with the lock held.</summary>
    private HashSet<string> Learned()
    {
        if (_learned is null)
        {
            try
            {
                _learned = new HashSet<string>(JsonSerializer.Deserialize<string[]>(File.ReadAllText(LearnedFile)) ?? [], StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _learned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        return _learned;
    }

    /// <summary>The one that is being made already, also for someone else, or a new one.</summary>
    private Making Take(Guid item, FileSound sound, string? language, string? to)
    {
        var changed = File.GetLastWriteTimeUtc(sound.Path).Ticks;
        var key = string.Create(CultureInfo.InvariantCulture, $"{to}/{ModelStore.Chosen.Id}/{changed}/{sound.Stream}/{sound.Path}");
        lock (_lock)
        {
            foreach (var old in _making.Where(m => m.Value.Readers == 0 && m.Value.Viewer.Over && Stopwatch.GetElapsedTime(m.Value.Used) > TimeSpan.FromMinutes(30)).ToList())
            {
                _making.Remove(old.Key);
            }

            if (!_making.TryGetValue(key, out var making) || (making.Viewer.Over && !making.Viewer.Shown.Complete) || making.Viewer.Stop.IsCancellationRequested)
            {
                making = new Making { Viewer = listener.MakeWhole(sound, language, to), Item = item };
                _making[key] = making;
                _ = Task.Run(() => WatchAsync(making), CancellationToken.None);
            }

            making.Readers++;
            return making;
        }
    }

    /// <summary>Stops the work when nobody waits for it or plays that video any more. What was heard is kept.</summary>
    private async Task WatchAsync(Making making)
    {
        while (!making.Viewer.Over && !lifetime.ApplicationStopping.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            lock (_lock)
            {
                if (making.Readers == 0 && Stopwatch.GetElapsedTime(making.Used) > TimeSpan.FromSeconds(30) && !sessions.Sessions.Any(s => s.NowPlayingItem?.Id == making.Item))
                {
                    making.Viewer.Stop.Cancel();
                    return;
                }
            }
        }
    }

    private static async Task WriteAsync(Viewer making, HttpResponse response, bool web, double position, CancellationToken cancellationToken)
    {
        var number = 0;
        var sent = -1d;
        var last = Stopwatch.GetTimestamp();
        await SendAsync(web ? "WEBVTT\n\n" : string.Empty).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false); // the app hears at once that there is something

        while (true)
        {
            var over = making.Over; // first this, so nothing that was added before it is missed
            var to = making.Shown.HeardFrom(0);
            var whole = to == double.MaxValue;
            var lines = making.Shown.Everything().Lines.Where(l => l.Start > sent && l.Start < to - 0.5).ToList();

            // The next line decides how long one stays, so the last one waits for it.
            var ready = whole ? lines.Count : lines.Count - 1;
            if (ready > 0)
            {
                await SendAsync(SubtitleText.Write(lines, ready, web, ref number)).ConfigureAwait(false);
                sent = lines[ready - 1].Start;
            }

            if (whole)
            {
                if (number == 0)
                {
                    await SendAsync(SubtitleText.Write([new Line(position, position + 10, "Nothing that is said was heard in this video.")], 1, web, ref number)).ConfigureAwait(false);
                }

                return;
            }

            if (over)
            {
                // Say why in the place where the person is watching, or where the words stop.
                var from = Math.Max(position, sent + 0.01);
                var why = making.State switch
                {
                    "unavailable" => making.To is null ? "These subtitles aren't available at this time." : making.Message ?? "These subtitles aren't available at this time.",
                    "failed" => making.Message ?? "These subtitles couldn't be made. The details are in Jellyfin's log.",
                    _ => "The rest of these subtitles wasn't made. Pick them again to go on."
                };
                var rest = lines.Skip(Math.Max(0, ready)).Append(new Line(Math.Max(from, lines.Count > 0 ? lines[^1].End : 0), from + 20, why)).ToList();
                await SendAsync(SubtitleText.Write(rest, rest.Count, web, ref number)).ConfigureAwait(false);
                return;
            }

            if (Stopwatch.GetElapsedTime(last) > TimeSpan.FromSeconds(10))
            {
                await SendAsync("\n").ConfigureAwait(false); // or the connection may be closed for being quiet
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        async Task SendAsync(string text)
        {
            if (text.Length > 0)
            {
                await response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                last = Stopwatch.GetTimestamp();
            }
        }
    }
}
