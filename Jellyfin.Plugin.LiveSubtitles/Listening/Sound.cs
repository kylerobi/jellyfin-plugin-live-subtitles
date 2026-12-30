using System.Globalization;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.LiveSubtitles.Listening;

/// <summary>Sound from one place to the next. Times are the player's, in seconds.</summary>
public interface ISound
{
    /// <summary>Gets a value indicating whether it's still being broadcast.</summary>
    bool Live { get; }

    /// <summary>Gets up to where there is sound now.</summary>
    double Edge { get; }

    /// <summary>Gets a value indicating whether nothing more will come after <see cref="Edge"/>.</summary>
    bool Ended { get; }

    /// <summary>The sound from about this time on, a few seconds of it, or null when there isn't more yet.</summary>
    Task<(double Start, float[] Samples, double End)?> ReadAsync(double from, CancellationToken cancellationToken);
}

/// <summary>A movie or episode. Only the part that is needed is read.</summary>
/// <param name="reader">Reads it.</param>
/// <param name="path">The file.</param>
/// <param name="streamIndex">ffmpeg's number of the sound.</param>
/// <param name="length">How long the video is, in seconds.</param>
/// <param name="all">All of it is needed, so read a lot at a time, and the next part while this one is listened to.</param>
public sealed class FileSound(AudioReader reader, string path, int streamIndex, double length, bool all = false) : ISound
{
    private readonly double _part = all ? 60 : 6;
    private double _length = length > 0 ? length : double.MaxValue;
    private (double From, Task<float[]> Samples)? _next;

    public string Path => path;

    /// <summary>Gets ffmpeg's number of the sound.</summary>
    public int Stream => streamIndex;

    public bool Live => false;

    public double Edge => _length;

    public bool Ended => true;

    public async Task<(double Start, float[] Samples, double End)?> ReadAsync(double from, CancellationToken cancellationToken)
    {
        if (from >= _length - 0.05)
        {
            return null;
        }

        var samples = await (_next is { } next && Math.Abs(next.From - from) < 0.001 ? next.Samples : SamplesAsync(from, cancellationToken)).ConfigureAwait(false);
        var end = from + (samples.Length / (double)SpeechEngine.SampleRate);
        if (samples.Length < (_part - 0.5) * SpeechEngine.SampleRate)
        {
            _length = Math.Min(_length, Math.Max(end, from + 0.05)); // the sound ends here
        }

        _next = all && end < _length - 0.05 ? (end, SamplesAsync(end, cancellationToken)) : null;
        return (from, samples, end);
    }

    private Task<float[]> SamplesAsync(double from, CancellationToken cancellationToken) => reader.SamplesAsync(path, streamIndex, from, _part, cancellationToken);
}

/// <summary>
/// A channel, as Jellyfin is sending it to one player. It comes in pieces (HLS) that Jellyfin's ffmpeg writes to the disk, so
/// it's listened to there: no second connection to the channel, and the times are the ones the player has.
/// </summary>
public sealed class LiveSound(AudioReader reader, ITranscodeManager transcodes, TranscodingJob job) : ISound
{
    private readonly string _playlist = Path.ChangeExtension(job.Path!, ".m3u8");
    private List<Segment> _segments = [];
    private int _silent;

    /// <param name="Start">When it starts, by the playlist.</param>
    private sealed record Segment(string File, double Start, double Length);

    public bool Live => true;

    /// <summary>Gets what the stream's own clock says more than the playlist.</summary>
    public double? Clock { get; private set; }

    public double Edge => _segments.Count > 0 ? _segments[^1].Start + _segments[^1].Length : 0;

    /// <summary>Gets the pieces so far, by the playlist.</summary>
    public IReadOnlyList<(double Start, double Length)> Pieces => _segments.Select(s => (s.Start, s.Length)).ToList();

    /// <summary>Gets the longest a piece may be, by the playlist.</summary>
    public int Target { get; private set; }

    /// <summary>Gets the length of the longest piece, which is how far behind the broadcast the newest one can be.</summary>
    public double LongestPiece => _segments.Count > 0 ? _segments.TakeLast(20).Max(s => s.Length) : 0;

    /// <summary>Gets a value indicating whether there's no sound in the channel at all.</summary>
    public bool Silent => _silent >= 3;

    // The player started again with another stream, or stopped.
    public bool Ended => job.HasExited || !ReferenceEquals(transcodes.GetTranscodingJob(job.Path!, TranscodingJobType.Hls), job);

    /// <summary>Looks for new pieces.</summary>
    public void Refresh()
    {
        string text;
        try
        {
            using var stream = new FileStream(_playlist, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var file = new StreamReader(stream);
            text = file.ReadToEnd();
        }
        catch (IOException)
        {
            return; // not there yet, or gone
        }

        var folder = Path.GetDirectoryName(_playlist)!;
        var segments = new List<Segment>();
        double start = 0, length = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                _ = double.TryParse(line[8..].Split(',')[0], CultureInfo.InvariantCulture, out length);
            }
            else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal) && int.TryParse(line[22..], CultureInfo.InvariantCulture, out var target))
            {
                Target = target;
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                segments.Add(new Segment(Path.Combine(folder, Path.GetFileName(line)), start, length));
                start += length;
            }
        }

        if (segments.Count >= _segments.Count)
        {
            _segments = segments; // otherwise it was read while being written
        }
    }

    public async Task<(double Start, float[] Samples, double End)?> ReadAsync(double from, CancellationToken cancellationToken)
    {
        Refresh();
        var next = _segments.FirstOrDefault(s => s.Start + s.Length > from + 0.05);
        if (next is null)
        {
            return null;
        }

        var end = next.Start + next.Length;
        string[] files = [next.File];
        if (Path.GetExtension(next.File) is ".mp4")
        {
            files = [Path.ChangeExtension(_playlist, null) + "-1.mp4", next.File]; // Jellyfin's name for the header
        }

        try
        {
            var (samples, picture, sound) = await reader.SegmentAsync(files, cancellationToken).ConfigureAwait(false);
            if ((picture ?? sound) - next.Start is { } clock && (Clock is not { } known || Math.Abs(known - clock) > 1))
            {
                Clock = clock; // sound can start a bit beside the picture, so small differences mean nothing
            }

            _silent = samples.Length > 0 ? 0 : _silent + 1;

            // The player shows the first picture of a piece at the piece's start. Sound can start a bit earlier or later.
            var offset = picture is { } p && sound is { } s && Math.Abs(s - p) < 5 ? s - p : 0;
            return (next.Start + offset, samples, end);
        }
        catch (FileNotFoundException)
        {
            return (next.Start, [], end);
        }
    }
}
