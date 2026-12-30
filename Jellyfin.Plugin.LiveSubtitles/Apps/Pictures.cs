using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// Gives Jellyfin's ffmpeg the subtitles as pictures to lay over the video, four each second, while it converts that video for
/// an app. ffmpeg can't go on without the next picture, so it waits by itself until the words are there: nothing is made ahead,
/// and the words are never late in the picture.
/// </summary>
public sealed partial class Pictures(Listener listener, AudioReader reader, IMediaEncoder encoder, Wanted wanted, IHttpContextAccessor requests, ILogger<Pictures> logger)
{
    private const double PerSecond = 4;

    /// <summary>How far ahead of what the app asked for to go, in seconds. Apps ask for about a minute in advance themselves.</summary>
    private const double Ahead = 45;

    /// <summary>What an app needs before it starts to play, or has left when it's about to stop, in seconds.</summary>
    private const double Buffer = 12;

    private const double Skip = 10;

    internal const string Warning = "Live Subtitles are made from the sound. They can be wrong and can slow down your stream.\nOther subtitles are the better choice if there are any.";

    /// <summary>Who has seen the warning, so it doesn't come back each time they go somewhere else in the video.</summary>
    private readonly ConcurrentDictionary<string, long> _warned = new();

    [GeneratedRegex("""(?:\s+-(?:analyzeduration|probesize|ss|canvas_size)\s+\S+|\s+-noaccurate_seek)*\s+-i file:"/live-subtitles-from-the-sound\.sup" ?""")]
    private static partial Regex OwnInput();

    [GeneratedRegex("""\s-i\s+(?:file:)?"((?:\\.|[^"\\])*)" ?""")]
    private static partial Regex MainInput();

    [GeneratedRegex(@"-ss\s+(\S+)")]
    private static partial Regex Seek();

    [GeneratedRegex(@"\s-map\s+\d")]
    private static partial Regex AnyMap();

    [GeneratedRegex(@"\s-map\s+-0:\d+\s")]
    private static partial Regex NoVideo();

    /// <summary>Passes on calls to Jellyfin's converter, and steps in when the video needs our subtitles.</summary>
    public static object? Call(IServiceProvider services, ITranscodeManager inner, MethodInfo method, object?[] arguments)
    {
        var answer = Start(services, inner, method, arguments);
        return answer is Task<TranscodingJob> starting && arguments is [StreamState state, ..]
            ? services.GetRequiredService<Conversions>().AddAsync(starting, state)
            : answer;
    }

    private static object? Start(IServiceProvider services, ITranscodeManager inner, MethodInfo method, object?[] arguments)
        => method.Name == nameof(ITranscodeManager.StartFfMpeg) && arguments is [StreamState state, string output, string command, _, TranscodingJobType type, CancellationTokenSource, ..] && OwnInput().IsMatch(command)
            ? services.GetRequiredService<Pictures>().StartAsync(inner, method, arguments, state, output, command, type)
            : Wrapped<ITranscodeManager>.Pass(inner, method, arguments);

    private async Task<TranscodingJob> StartAsync(ITranscodeManager inner, MethodInfo method, object?[] arguments, StreamState state, string output, string command, TranscodingJobType type)
    {
        var to = wanted.Language(requests.HttpContext is { } context ? Wanted.UserOf(context.User) : null);
        var over = new CancellationTokenSource();
        var address = Path.Combine(Path.GetTempPath(), $"lsub-{Guid.NewGuid():N}.sock");
        Socket? door = null;
        Feed? feed = null;
        try
        {
            door = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            door.Bind(new UnixDomainSocketEndPoint(address));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(address, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            door.Listen(1);
            feed = (await PrepareAsync(state, command, over.Token).ConfigureAwait(false)) with { To = to };
            arguments[2] = OwnInput().Replace(
                command,
                string.Create(CultureInfo.InvariantCulture, $" -probesize 32 -analyzeduration 0 -threads 1 -f image2pipe -c:v png -framerate {PerSecond} -itsoffset {feed.Origin + feed.Shift:0.000} -i \"unix:{address}\" ").Replace("$", "$$", StringComparison.Ordinal),
                1);
            if (!AnyMap().IsMatch(command))
            {
                // Jellyfin doesn't number the streams of some channels. It then leaves the choice to ffmpeg, but still takes the
                // video out by number, which ends in an error. With an overlay, ffmpeg doesn't choose the plain video anyway.
                arguments[2] = NoVideo().Replace((string)arguments[2]!, " ", 1);
            }

            _ = Task.Run(() => FeedAsync(feed, door, address, () => inner.GetTranscodingJob(output, type), over), CancellationToken.None);
            return await ((Task<TranscodingJob>)Wrapped<ITranscodeManager>.Pass(inner, method, arguments)!).ConfigureAwait(false);
        }
        catch
        {
            await over.CancelAsync().ConfigureAwait(false);
            if (feed is null)
            {
                door?.Dispose();
                File.Delete(address);
            }

            throw;
        }
    }

    /// <param name="Origin">Where in the video the pictures start, in seconds.</param>
    /// <param name="Shift">What ffmpeg's clock says more than ours.</param>
    /// <param name="End">Where the video ends.</param>
    /// <param name="Sound">What to listen to, or null when there's nothing.</param>
    private sealed record Feed(double Origin, double Shift, double End, bool Live, ISound? Sound, StreamState State)
    {
        /// <summary>Gets the language to translate to, or null.</summary>
        public string? To { get; init; }
    }

    private async Task<Feed> PrepareAsync(StreamState state, string command, CancellationToken cancellationToken)
    {
        var (width, height) = (state.SubtitleStream!.Width ?? 1920, state.SubtitleStream.Height ?? 1080);
        logger.LogInformation("Drawing Live Subtitles into the video for {App}, at {Width}x{Height}", state.UserAgent, width, height);
        var from = Seek().Match(command) is { Success: true } seek && Seconds(seek.Groups[1].Value) is { } start ? start : 0;
        var end = (state.RunTimeTicks ?? state.MediaSource.RunTimeTicks) is { } ticks and > 0 ? ticks / (double)TimeSpan.TicksPerSecond : double.MaxValue;
        var kept = command.Contains("-copyts", StringComparison.Ordinal);
        if (state.MediaSource.IsInfiniteStream || !string.IsNullOrEmpty(state.MediaSource.LiveStreamId))
        {
            var input = MainInput().Match(command);
            if (!input.Success)
            {
                return new Feed(0, 0, end, true, null, state);
            }

            var channel = ChannelSound.Open(encoder, input.Groups[1].Value.Replace("\\\"", "\"", StringComparison.Ordinal), state.MediaSource.RequiredHttpHeaders, state.AudioStream?.Index);
            var first = await channel.FirstAsync(cancellationToken).ConfigureAwait(false);
            if (first is null)
            {
                channel.Dispose();
                return new Feed(0, 0, double.MaxValue, true, null, state);
            }

            // Both read the same channel, so it has the same times in both. Without -copyts ffmpeg starts at 0.
            return new Feed(first.Value, kept ? 0 : -first.Value, double.MaxValue, true, channel, state);
        }

        // Some files (M2TS) don't start at 0.
        var shift = !kept ? -from : command.Contains("-start_at_zero", StringComparison.Ordinal) ? 0 : await reader.StartAsync(state.MediaPath, cancellationToken).ConfigureAwait(false);
        return new Feed(Math.Floor(from * PerSecond) / PerSecond, shift, end, false, listener.SoundOf(state.MediaSource, state.AudioStream?.Index)?.Sound, state);
    }

    internal static double? Seconds(string time)
    {
        var seconds = 0d;
        foreach (var part in time.Split(':'))
        {
            if (!double.TryParse(part, CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            seconds = (seconds * 60) + number;
        }

        return seconds;
    }

    private async Task FeedAsync(Feed feed, Socket door, string address, Func<TranscodingJob?> findJob, CancellationTokenSource over)
    {
        Viewer? viewer = null;
        try
        {
            using var drawing = new Drawing(feed.State.SubtitleStream!.Width ?? 1920, feed.State.SubtitleStream.Height ?? 1080);
            if (feed.Sound is { } sound)
            {
                viewer = listener.Start($"app/{feed.State.Request.DeviceId}", sound, feed.State.AudioStream?.Language, feed.Origin, feed.To, true);
            }

            Socket ffmpeg;
            using (var soon = CancellationTokenSource.CreateLinkedTokenSource(over.Token))
            {
                soon.CancelAfter(TimeSpan.FromSeconds(60));
                ffmpeg = await door.AcceptAsync(soon.Token).ConfigureAwait(false);
            }

            using var _ = ffmpeg;
            File.Delete(address);
            await SendAsync(feed, viewer, drawing, ffmpeg, findJob, over.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException)
        {
            // The person stopped watching or went somewhere else in the video.
            logger.LogDebug(ex, "Live Subtitles for an app ended");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't draw Live Subtitles into the picture");
        }
        finally
        {
            if (viewer is not null)
            {
                await viewer.Stop.CancelAsync().ConfigureAwait(false);
            }

            (feed.Sound as IDisposable)?.Dispose();
            door.Dispose();
            File.Delete(address);
        }
    }

    private async Task SendAsync(Feed feed, Viewer? viewer, Drawing drawing, Socket ffmpeg, Func<TranscodingJob?> findJob, CancellationToken cancellationToken)
    {
        var began = Stopwatch.GetTimestamp();
        var channel = feed.Sound as ChannelSound;
        var warn = !feed.Live && Warn(feed.State.Request.PlaySessionId ?? feed.State.Request.DeviceId ?? string.Empty);
        double skipTo = feed.Origin, messageFrom = double.MaxValue, waitedFrom = feed.Origin;
        var skipped = 0;
        var any = false;
        long? waiting = null;
        for (long count = 0; ; count++)
        {
            var at = feed.Origin + (count / PerSecond);
            if (at > feed.End + 1)
            {
                return;
            }

            while (true)
            {
                if (findJob() is not { HasExited: false } job)
                {
                    return;
                }

                // How far the app is. ffmpeg starts again when someone goes somewhere else, so this only goes forward.
                var asked = feed.Live ? double.MaxValue : job.DownloadPositionTicks is { } ticks ? Math.Max(feed.Origin, ticks / (double)TimeSpan.TicksPerSecond)
                    : feed.Origin + (job.Type == TranscodingJobType.Hls && !any ? 0 : Stopwatch.GetElapsedTime(began).TotalSeconds);
                viewer?.Tell(at, true);
                if (viewer is null || viewer.Over || channel?.Jumped == true)
                {
                    break;
                }

                if (at <= asked + Ahead && (viewer.Knows(at) || at < skipTo))
                {
                    break;
                }

                if (at <= asked + Buffer && !viewer.Knows(at))
                {
                    // The person is waiting for this.
                    waiting ??= Stopwatch.GetTimestamp();
                    var waited = Stopwatch.GetElapsedTime(waiting.Value).TotalSeconds;
                    if (waited > (viewer.Message is not null ? 1 : any ? 8 : feed.Live ? 25 : 20))
                    {
                        skipTo = at + Skip;
                        waitedFrom = at;
                        if (viewer.Message is null && ++skipped >= 3)
                        {
                            logger.LogInformation("Stopped making Live Subtitles for an app: this server is too busy to keep up");
                            viewer.End("unavailable", Listener.Unavailable(feed.Live));
                            viewer.Stop.Cancel();
                        }

                        break;
                    }
                }

                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            }

            if (viewer is null || channel?.Jumped == true)
            {
                return; // the video goes on without them
            }

            var bottom = string.Empty;
            if (viewer.Over && viewer.State != "ended")
            {
                messageFrom = Math.Min(messageFrom, at);
                if (at > messageFrom + 8)
                {
                    return;
                }

                bottom = viewer.Message ?? Listener.Unavailable(feed.Live);
            }
            else if (viewer.Over)
            {
                return;
            }
            else if (viewer.Knows(at))
            {
                waiting = null;
                any = true;
                bottom = viewer.LineAt(at + (0.5 / PerSecond)) ?? string.Empty;
            }
            else if (viewer.Message is { } message && at < waitedFrom + 5)
            {
                waiting = null;
                bottom = message;
            }
            else
            {
                waiting = null;
            }

            var picture = drawing.Picture(warn && at < feed.Origin + 8 ? Warning : string.Empty, bottom);
            for (var sent = 0; sent < picture.Length;)
            {
                sent += await ffmpeg.SendAsync(picture.AsMemory(sent), SocketFlags.None, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool Warn(string session)
    {
        foreach (var (old, when) in _warned)
        {
            if (Stopwatch.GetElapsedTime(when) > TimeSpan.FromHours(12))
            {
                _warned.TryRemove(old, out _);
            }
        }

        return _warned.TryAdd(session, Stopwatch.GetTimestamp());
    }
}
