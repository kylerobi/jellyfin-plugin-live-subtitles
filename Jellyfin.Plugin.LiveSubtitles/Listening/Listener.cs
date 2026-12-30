using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Listening;

/// <summary>Subtitles being made for one player.</summary>
public sealed class Viewer
{
    private readonly Lock _lock = new();
    private double _at;
    private double _done;
    private bool _paused;
    private long _told = Stopwatch.GetTimestamp();

    public Guid Id { get; } = Guid.NewGuid();

    public required string Owner { get; init; }

    public required bool Live { get; init; }

    /// <summary>
    /// Gets a value indicating whether the video waits for the words, as it does in apps with a player of their own. Then
    /// it can take a while to see whether the server is fast enough: at first both are as busy as they can be.
    /// </summary>
    public bool Drawn { get; init; }

    /// <summary>Gets starting, running, unavailable (the server is too busy), failed or ended.</summary>
    public string State { get; private set; } = "starting";

    public string? Message { get; set; }

    /// <summary>Gets or sets up to where the channel is there now, in the player's time.</summary>
    public double Edge { get; set; }

    /// <summary>Gets or sets how far behind the channel's newest sound the player should be, so subtitles are there in time.</summary>
    public double Behind { get; set; }

    /// <summary>Gets or sets the part of the time that is spent on this one's words.</summary>
    public double Load { get; set; }

    /// <summary>Gets or sets up to where the sound has been listened to.</summary>
    public double Done
    {
        get => Volatile.Read(ref _done);
        set => Volatile.Write(ref _done, value);
    }

    /// <summary>Gets the device of a web player, which may still have the video converted with other subtitles in it.</summary>
    public string? Device { get; init; }

    /// <summary>Gets what was heard so far, by this one, others and earlier ones.</summary>
    public Transcript Words { get; init; } = new();

    /// <summary>Gets a value indicating whether nobody is watching: it only listens to the little that is still missing.</summary>
    public bool Filling { get; init; }

    /// <summary>Gets a value indicating whether an app waits for the whole file, so that doesn't wait for others.</summary>
    public bool Hurry { get; init; }

    /// <summary>Up to where everything from this time on has been listened to, or the time itself when nothing has.</summary>
    public double HeardFrom(double at) => Words.HeardFrom(at);

    /// <summary>Whether the words of this moment are there.</summary>
    public bool Knows(double at) => (Live ? Done : HeardFrom(at)) >= at + 0.3;

    public CancellationTokenSource Stop { get; } = new();

    /// <summary>Gets where the player is now, going by what it last said.</summary>
    public double At
    {
        get
        {
            lock (_lock)
            {
                return _at + (_paused ? 0 : Math.Min(5, Quiet.TotalSeconds));
            }
        }
    }

    /// <summary>Gets how long ago the player last asked for new subtitles.</summary>
    public TimeSpan Quiet => Stopwatch.GetElapsedTime(Volatile.Read(ref _told));

    public bool Over => State is not ("starting" or "running");

    public void Tell(double at, bool paused)
    {
        lock (_lock)
        {
            _at = at;
            _paused = paused;
            Volatile.Write(ref _told, Stopwatch.GetTimestamp());
        }
    }

    public IReadOnlyList<Line> After(int count) => Words.Skip(count);

    public IReadOnlyList<Line> Between(double from, double to) => Words.Between(from, to);

    public string? LineAt(double at) => Words.LineAt(at);

    public void Running() => State = "running";

    public void End(string state, string? message)
    {
        Message = message;
        State = state;
        Load = 0;
    }
}

/// <summary>
/// Makes subtitles from the sound while someone watches. Everyone's sound goes through one speech engine, one piece at a time,
/// so the time that takes shows how much more this server can do.
/// </summary>
public sealed class Listener(
    AudioReader reader,
    ModelStore models,
    IMediaSourceManager sources,
    ITranscodeManager transcodes,
    ILocalizationManager languages,
    KeptStore kept,
    Conversions conversions,
    IHostApplicationLifetime lifetime,
    ILogger<Listener> logger)
{
    /// <summary>The part of the time that may go to all of these together. The rest is for pieces that take longer than usual.</summary>
    private const double MostLoad = 0.7;

    private const double MostLoadDrawn = 0.9;

    /// <summary>How far ahead of the player to work, in seconds.</summary>
    private const double Ahead = 40;

    private const int Most = 12;

    /// <summary>The part of a video after which the rest is listened to as well.</summary>
    private const double MostlyHeard = 0.8;

    /// <summary>A few seconds of sound that aren't text by now come too late for anyone.</summary>
    private static readonly TimeSpan TooLong = TimeSpan.FromSeconds(25);

    /// <summary>The first time takes long on a graphics card, but not this long.</summary>
    private static readonly TimeSpan LongestStart = TimeSpan.FromSeconds(15);

    /// <summary>Browsers let a page in the background ask only once a minute.</summary>
    private static readonly TimeSpan Gone = TimeSpan.FromSeconds(75);

    private readonly ConcurrentDictionary<Guid, Viewer> _all = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly SemaphoreSlim _help = new(1, 1);
    private SpeechEngine? _engine;
    private string? _engineFor;
    private bool _onGpu;
    private int _users;

    /// <summary>Gets how many are being made now. Those that only show what was kept don't count.</summary>
    public int Count => Volatile.Read(ref _users);

    /// <summary>Gets the part of the time that all of them take together.</summary>
    public double Load => _all.Values.Sum(l => l.Load);

    internal static string Unavailable(bool live) => live
        ? "Subtitles on Live TV aren't available at this time."
        : "Live Subtitles aren't available at this time.";

    private static bool MayFallBack => Plugin.Instance?.Configuration.ProcessorWhenBusy == true;

    public Viewer? Find(Guid id, string owner) => _all.GetValueOrDefault(id) is { } found && found.Owner == owner ? found : null;

    /// <summary>Starts with what a player is showing. Null when that can't be found.</summary>
    /// <param name="owner">Whose player it is.</param>
    /// <param name="device">Its device, which a channel must have been started from.</param>
    /// <param name="playSession">Jellyfin's id for what it plays, for a channel.</param>
    /// <param name="video">The movie or episode, or null for a channel.</param>
    /// <param name="sourceId">Which version of it.</param>
    /// <param name="audioIndex">The chosen sound, by Jellyfin's number.</param>
    /// <param name="at">Where the player is.</param>
    public Viewer? Start(string owner, string? device, string? playSession, Video? video, string? sourceId, int? audioIndex, double at)
    {
        foreach (var old in _all.Values.Where(l => l.Over && l.Quiet > TimeSpan.FromMinutes(2)).ToList())
        {
            _all.TryRemove(old.Id, out _);
        }

        ISound sound;
        string? language;
        if (video is null)
        {
            if (string.IsNullOrEmpty(playSession) || transcodes.GetTranscodingJob(playSession) is not { Type: TranscodingJobType.Hls, Path: not null } job
                || !string.Equals(job.DeviceId, device, StringComparison.Ordinal))
            {
                return null;
            }

            sound = new LiveSound(reader, transcodes, job);
            language = job.MediaSource?.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio)?.Language;
        }
        else
        {
            var all = sources.GetStaticMediaSources(video, false).Where(s => s.Protocol == MediaProtocol.File && !string.IsNullOrEmpty(s.Path)).ToList();
            if ((all.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault()) is not { } source
                || SoundOf(source, audioIndex) is not { } found)
            {
                return null;
            }

            (sound, language) = found;
        }

        return Start(owner, sound, language, at, device: device);
    }

    /// <summary>The sound of a movie or episode, and its language.</summary>
    /// <param name="source">Which version of it.</param>
    /// <param name="audioIndex">The chosen sound, by Jellyfin's number.</param>
    /// <param name="all">Whether all of it will be listened to.</param>
    public (ISound Sound, string? Language)? SoundOf(MediaSourceInfo source, int? audioIndex, bool all = false)
    {
        var voices = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var voice = voices.FirstOrDefault(s => s.Index == audioIndex) ?? voices.FirstOrDefault(s => s.Index == source.DefaultAudioStreamIndex) ?? voices.FirstOrDefault();

        return voice is null ? null : (new FileSound(reader, source.Path, IndexInFile(source, voice), (source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond, all), voice.Language);
    }

    /// <summary>Jellyfin's own numbers count external subtitles first; ffmpeg doesn't know those.</summary>
    internal static int IndexInFile(MediaSourceInfo source, MediaStream voice) => source.MediaStreams.Count(s => !s.IsExternal && s.Index < voice.Index);

    /// <summary>Starts with this sound.</summary>
    public Viewer Start(string owner, ISound sound, string? language, double at, bool drawn = false, string? device = null)
    {
        var words = sound is FileSound file ? kept.Take(file.Path, file.Stream) : new Transcript();
        var listening = new Viewer { Owner = owner, Live = sound.Live, Done = at, Drawn = drawn, Words = words, Device = device };
        listening.Tell(at, false);
        _ = Task.Run(() => RunAsync(listening, sound, Code(language)), CancellationToken.None);
        _all[listening.Id] = listening;
        return listening;
    }

    /// <summary>Listens to everything in a movie or episode that wasn't heard before, as fast as it goes.</summary>
    public Viewer MakeWhole(FileSound sound, string? language)
    {
        var making = new Viewer { Owner = "nobody", Live = false, Filling = true, Hurry = true, Words = kept.Take(sound.Path, sound.Stream) };
        if (making.Words.Complete)
        {
            kept.Release(making.Words);
            making.End("ended", null);
        }
        else
        {
            _ = Task.Run(() => RunAsync(making, sound, Code(language)), CancellationToken.None);
        }

        return making;
    }

    /// <summary>Two-letter code that the speech model knows, or null when the language is unknown.</summary>
    private string? Code(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.ToLowerInvariant() is "und" or "mis" or "mul" or "zxx" or "unk")
        {
            return null;
        }

        var code = (languages.FindLanguageInfo(language)?.TwoLetterISOLanguageName ?? language).ToLowerInvariant().Split('-', '_')[0];
        return code switch { "nb" or "nob" => "no", "iw" => "he", "fil" => "tl", "yue" or "cmn" => "zh", _ => code };
    }

    private async Task RunAsync(Viewer listening, ISound sound, string? language)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(listening.Stop.Token, lifetime.ApplicationStopping);
        var counted = false;
        try
        {
            if (!listening.Live && !listening.Filling && !await UntilNeededAsync(listening, stop.Token).ConfigureAwait(false))
            {
                return;
            }

            counted = true;
            if (Interlocked.Increment(ref _users) > Most)
            {
                listening.End("unavailable", Unavailable(listening.Live));
                return;
            }

            if (listening.Device is { } device && sound is FileSound video)
            {
                await conversions.EndOldAsync(transcodes, device, video.Path, stop.Token).ConfigureAwait(false);
            }

            if (await ChooseAsync(stop.Token).ConfigureAwait(false) is not { } card)
            {
                listening.End("unavailable", Unavailable(listening.Live));
                return;
            }

            var download = models.Start(ModelStore.Chosen);
            if (!download.IsCompleted)
            {
                listening.Message = $"Downloading the speech model ({ModelStore.Chosen.Megabytes} MB, only the first time)…";
            }

            var model = await download.WaitAsync(stop.Token).ConfigureAwait(false);
            listening.Message = null;
            await PrepareAsync(model, card, stop.Token).ConfigureAwait(false);
            using var helping = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var help = listening.Hurry && _onGpu && Plugin.Instance?.Configuration.ProcessorToo == true && sound is FileSound whole
                ? Task.Run(() => HelpAsync(listening.Words, whole, language, model, helping.Token), CancellationToken.None)
                : Task.CompletedTask;
            try
            {
                await ListenAsync(listening, sound, language, model, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                await helping.CancelAsync().ConfigureAwait(false);
                await help.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            listening.End("ended", null);
        }
        catch (TimeoutException)
        {
            logger.LogInformation("No Live Subtitles now: the graphics card is far too slow at the moment");
            listening.End("unavailable", Unavailable(listening.Live));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't make Live Subtitles");
            listening.End("failed", ex is IOException && models.Error is not null && ex.Message == models.Error ? ex.Message : "Live Subtitles couldn't be made. The details are in Jellyfin's log.");
        }
        finally
        {
            listening.Load = 0;
            if (counted && Interlocked.Decrement(ref _users) == 0)
            {
                _ = Task.Run(PutAwayAsync, CancellationToken.None);
            }

            if (kept.Release(listening.Words) && listening is { State: "ended", Filling: false } && sound is FileSound file)
            {
                FillIn(listening.Words, file, language);
            }
        }
    }

    /// <summary>Waits while everything the person sees soon was heard before. False when they're gone.</summary>
    private static async Task<bool> UntilNeededAsync(Viewer listening, CancellationToken cancellationToken)
    {
        while (listening.At is var at && listening.HeardFrom(at) > at + Ahead)
        {
            if (listening.Quiet > Gone)
            {
                listening.End("ended", null);
                return false;
            }

            if (listening.State == "starting")
            {
                listening.Running();
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// People skip the beginning and stop at the credits. When only a little is missing, that is listened to afterwards, so
    /// there's a whole subtitle file, for which no app needs the video converted.
    /// </summary>
    private void FillIn(Transcript words, FileSound sound, string? language)
    {
        bool Worth(Transcript heard) => heard is { Key: not null, Complete: false } && heard.Length() > sound.Edge * MostlyHeard;
        if (!Worth(words) || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return;
        }

        var again = kept.Take(sound.Path, sound.Stream);
        if (!Worth(again))
        {
            kept.Release(again); // the file was replaced, for example
            return;
        }

        var filling = new Viewer { Owner = "nobody", Live = false, Filling = true, Words = again };
        _ = Task.Run(() => RunAsync(filling, sound, language), CancellationToken.None);
    }

    /// <summary>The processor starts at the end of the video and works towards the graphics card, a few minutes at a time.</summary>
    private async Task HelpAsync(Transcript words, FileSound sound, string? language, string model, CancellationToken cancellationToken)
    {
        if (!await _help.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return; // it's helping someone else
        }

        try
        {
            if (await BusyAsync(false, cancellationToken).ConfigureAwait(false) is not null)
            {
                return;
            }

            while ((language ??= words.Language) is null)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false); // the graphics card finds out first
            }

            using var engine = Engines.Make(model, false, out _);
            while (words.LastGap(sound.Edge) is var (from, to) && to < double.MaxValue && to - from > 60)
            {
                var start = Math.Max(to - 120, (from + to) / 2);
                var samples = await reader.SamplesAsync(sound.Path, sound.Stream, start, to - start, cancellationToken).ConfigureAwait(false);

                // Start in the longest pause near there, so no word is cut in two.
                var speech = engine.FindSpeech(samples[..Math.Min(samples.Length, 15 * SpeechEngine.SampleRate)]);
                var pause = speech.Zip(speech.Skip(1), (a, b) => (At: (a.End + b.Start) / 2, Length: b.Start - a.End)).OrderByDescending(p => p.Length).FirstOrDefault();
                start += pause.At;
                samples = samples[Math.Min(samples.Length, (int)(pause.At * SpeechEngine.SampleRate))..];

                var writer = new SpeechWriter(() => engine, language, false);
                writer.MoveTo(start);
                writer.Add(start, samples);
                var heard = words.Begin(start);
                while (await writer.NextAsync(true, cancellationToken).ConfigureAwait(false) is { } made)
                {
                    words.Add(heard, writer.Start, made.Lines);
                }

                words.Add(heard, to, []);
            }
        }
        catch (OperationCanceledException)
        {
            // Everything is there.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The processor couldn't help the graphics card"); // which does all of it then
        }
        finally
        {
            _help.Release();
        }
    }

    private async Task ListenAsync(Viewer listening, ISound sound, string? language, string model, CancellationToken cancellationToken)
    {
        var words = listening.Words;
        var writer = new SpeechWriter(() => _engine!, language ?? words.Language, sound.Live);
        var saved = Stopwatch.GetTimestamp();
        var card = _onGpu;
        double late = 0, highest = 0;
        var measured = 0;
        var live = sound as LiveSound;
        live?.Refresh();

        // On a channel the player goes back a little, so start there.
        double Behind() => live is null ? 0 : live.LongestPiece + SpeechWriter.LongestInHurry + 2 + Math.Min(6, highest);
        var from = !sound.Live ? words.After(listening.At) : live is null ? listening.At : Math.Max(0, Math.Min(listening.At, live.Edge - Behind()));
        writer.MoveTo(from);
        var heard = words.Begin(from);
        if (from > listening.At + 1)
        {
            listening.Running(); // the first words are there already
        }

        var next = from;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (listening.Quiet > Gone)
            {
                listening.End("ended", null);
                return;
            }

            live?.Refresh();
            listening.Edge = live?.Edge ?? 0;
            listening.Behind = Behind();

            if (listening.Filling)
            {
                if (words.Complete)
                {
                    listening.End("ended", null);
                    return;
                }

                listening.Tell(words.After(0), true);
                if (Count > 1 && !listening.Hurry)
                {
                    await Task.Delay(2000, cancellationToken).ConfigureAwait(false); // people who are watching go first
                    continue;
                }
            }

            if (Stopwatch.GetElapsedTime(saved) > TimeSpan.FromMinutes(1))
            {
                saved = Stopwatch.GetTimestamp();
                kept.Save(words);
            }

            // The person went somewhere else in the video, or it goes faster than the words can be recognized.
            var at = listening.At;
            var needed = words.After(at);
            if (!sound.Live ? (needed > next + 1 || needed < writer.Start - 1) : at > next + 5)
            {
                next = needed;
                writer.MoveTo(next);
                heard = words.Begin(next);
                listening.Done = next;
            }

            if (next > at + Ahead)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var read = await sound.ReadAsync(next, cancellationToken).ConfigureAwait(false);
            if (read is { } part)
            {
                if (part.Samples.Length > 0)
                {
                    writer.Add(part.Start, part.Samples);
                }

                next = part.End;
            }
            else if (!sound.Live)
            {
                var before = next;
                await FinishAsync(true).ConfigureAwait(false);
                if (listening.Over)
                {
                    return;
                }

                if (next != before)
                {
                    continue;
                }

                listening.Done = double.MaxValue;
                words.Add(heard, next, []);
                words.End(next);

                if (listening.State == "starting")
                {
                    listening.Running(); // the sound is already over
                }

                await Task.Delay(listening.Filling ? 0 : 500, cancellationToken).ConfigureAwait(false); // the person may still go back
                continue;
            }
            else if (sound.Ended)
            {
                await FinishAsync(true).ConfigureAwait(false);
                if (!listening.Over)
                {
                    listening.End("ended", null);
                }

                return;
            }
            else
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (live?.Silent == true)
            {
                listening.End("failed", "This channel has no sound to make subtitles from.");
                return;
            }

            await FinishAsync(false).ConfigureAwait(false);
            if (listening.Over)
            {
                return;
            }
        }

        // When the graphics card turns out to be too slow, the processor gets one chance. It may be free.
        async Task<bool> SwitchAsync()
        {
            if (!card || !MayFallBack || (_onGpu && await BusyAsync(false, cancellationToken).ConfigureAwait(false) is not null))
            {
                return false;
            }

            card = false;
            if (_onGpu)
            {
                logger.LogInformation("The graphics card is too busy for Live Subtitles, so the processor takes over");
                await PrepareAsync(model, false, cancellationToken).ConfigureAwait(false);
            }

            (measured, late, highest, listening.Load) = (0, 0, 0, 0);
            return true;
        }

        async Task FinishAsync(bool all)
        {
            while (true)
            {
                Made? made;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TooLong);
                try
                {
                    await _one.WaitAsync(limit.Token).ConfigureAwait(false);
                    try
                    {
                        // Someone else who watches the same may have listened to this in the meantime.
                        if (!sound.Live && words.After(writer.Start) is var known && known > writer.Start + 1)
                        {
                            next = known;
                            writer.MoveTo(next);
                            heard = words.Begin(next);
                            listening.Done = next;
                            return;
                        }

                        made = await writer.NextAsync(all, limit.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _one.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (await SwitchAsync().ConfigureAwait(false))
                    {
                        next = heard.To; // that piece again
                        writer.MoveTo(next);
                        heard = words.Begin(next);
                        return;
                    }

                    logger.LogInformation("Stopped making Live Subtitles: this server is far too busy");
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                if (made is null)
                {
                    words.Add(heard, writer.Start, []);
                    listening.Done = writer.Start;
                    if (listening.State == "starting" && writer.Start > from + 5)
                    {
                        listening.Running(); // nobody is talking yet
                    }

                    return;
                }

                words.Add(heard, writer.Start, made.Lines);
                words.Language = writer.Language;
                listening.Done = writer.Start;

                // Is this server fast enough, together with the others?
                measured++;
                highest = Math.Max(highest * 0.95, made.Seconds);
                var load = made.Seconds / Math.Max(1, made.Length);
                listening.Load = measured == 1 ? load : (listening.Load * 0.8) + (load * 0.2);
                if (listening.Hurry ? measured == 6 && listening.Load > MostLoadDrawn : listening.Drawn ? measured == 6 && Load > MostLoadDrawn : measured == 2 && (listening.Filling ? listening.Load : Load) > MostLoad)
                {
                    if (await SwitchAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    logger.LogInformation("No Live Subtitles now: they would keep the server busy {Load:0}% of the time", Load * 100);
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                late = made.Start + made.Length < listening.At ? late + made.Length : 0;
                if (late > 25)
                {
                    if (await SwitchAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    logger.LogInformation("Stopped making Live Subtitles: this server is too busy to keep up");
                    listening.End("unavailable", Unavailable(listening.Live));
                    return;
                }

                if (measured >= 2 && listening.State == "starting")
                {
                    listening.Running();
                }
            }
        }
    }

    /// <summary>
    /// Whether to use the graphics card (true) or the processor, or null when that's too busy. A video that Jellyfin converts
    /// can keep the card fully busy while the processor has hardly anything to do, so there's a setting to use that then.
    /// </summary>
    private async Task<bool?> ChooseAsync(CancellationToken cancellationToken)
    {
        double? busy = null;
        for (var tries = 0; tries < 4; tries++)
        {
            if (tries > 0)
            {
                // The video that was playing until now may still be converted for a moment.
                await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            }

            var card = Volatile.Read(ref _users) > 1 && _engine is not null ? _onGpu : GpuChoice.MayUseGpu() && !SpeechEngine.NoGpu;
            busy = await BusyAsync(card, cancellationToken).ConfigureAwait(false);
            if (busy is null)
            {
                return card;
            }

            if (card && MayFallBack && await BusyAsync(false, cancellationToken).ConfigureAwait(false) is null)
            {
                logger.LogInformation("The graphics card is {Busy:0}% busy, so the processor makes the Live Subtitles", busy * 100);
                return false;
            }
        }

        logger.LogInformation("No Live Subtitles now: the server is {Busy:0}% busy", busy * 100);
        return null;
    }

    /// <summary>How busy the graphics card or the processor is when that's too much to start with, or null when it isn't.</summary>
    private static async Task<double?> BusyAsync(bool card, CancellationToken cancellationToken)
    {
        var load = await ServerLoad.NowAsync(card, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(Plugin.Instance?.Configuration.Limit ?? 85, 10, 100) / 100.0;
        return load >= limit ? load : null;
    }

    /// <summary>Loads the speech model, and has it listen once: the first time takes much longer and says nothing about its speed.</summary>
    private async Task PrepareAsync(string model, bool gpuWanted, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var wanted = $"{model} {gpuWanted}";
            if (_engine is not null && (_engineFor == wanted || (Count > 1 && (gpuWanted || !_onGpu))))
            {
                return; // others are using it, so another setting waits until they're done
            }

            _engine?.Dispose();
            _engine = null;
            try
            {
                await LoadAsync(gpuWanted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_onGpu && !cancellationToken.IsCancellationRequested)
            {
                if (!MayFallBack)
                {
                    _engine?.Dispose();
                    _engine = null;
                    throw new TimeoutException();
                }

                logger.LogInformation("The graphics card is too slow for Live Subtitles now, so the processor makes them");
                _engine?.Dispose();
                await LoadAsync(false).ConfigureAwait(false);
            }
            catch (Exception ex) when (_onGpu && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The graphics card couldn't be used, so the processor does it");
                GpuChoice.Write("The graphics card couldn't be used: " + ex.Message);
                _engine?.Dispose();
                await LoadAsync(false).ConfigureAwait(false);
            }

            _engineFor = wanted;
        }
        finally
        {
            _one.Release();
        }

        async Task LoadAsync(bool useGpu)
        {
            _engine = Engines.Make(model, useGpu, out _onGpu);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_onGpu)
            {
                limit.CancelAfter(MayFallBack ? LongestStart : LongestStart * 4);
            }

            await _engine.WriteAsync(new float[SpeechEngine.SampleRate * 2], "en", limit.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Frees the memory a while after the last one, because people often start again right away.</summary>
    private async Task PutAwayAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Jellyfin is stopping, so do it now.
        }

        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _users) == 0)
            {
                _engine?.Dispose();
                _engine = null;
            }
        }
        finally
        {
            _one.Release();
        }
    }
}
