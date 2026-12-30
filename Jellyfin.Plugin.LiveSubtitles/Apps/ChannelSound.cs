using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Jellyfin.Plugin.LiveSubtitles.Services;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// The sound of a channel, read next to Jellyfin's own conversion of it. That one waits for the words, so it can't be listened
/// to itself. For most tuners both read the copy that Jellyfin keeps while a channel is open. Times are the channel's own.
/// </summary>
public sealed class ChannelSound : ISound, IDisposable
{
    private const double Part = 1;
    private readonly Process _process;
    private readonly TaskCompletionSource<double?> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<float[]> _parts = new();
    private double _next;
    private volatile bool _over;

    private ChannelSound(Process process)
    {
        _process = process;
        _ = Task.Run(TimesAsync);
        _ = Task.Run(SoundAsync);
    }

    public bool Live => true;

    public double Edge { get; private set; }

    public bool Ended
    {
        get
        {
            lock (_parts)
            {
                return _over && _parts.Count == 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether the channel's clock jumped, so the times aren't right any more.</summary>
    public bool Jumped { get; private set; }

    public static ChannelSound Open(IMediaEncoder encoder, string input, IReadOnlyDictionary<string, string>? headers, int? track)
    {
        var info = new ProcessStartInfo(encoder.EncoderPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        string[] sent = headers is { Count: > 0 } && input.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? ["-headers", string.Concat(headers.Select(h => $"{h.Key}: {h.Value}\r\n"))]
            : [];
        foreach (var argument in (string[])[
            "-hide_banner", "-nostats", "-nostdin", "-loglevel", "info", "-copyts", .. sent, "-i", input,
            "-map", track is >= 0 ? "0:" + track.Value.ToString(CultureInfo.InvariantCulture) : "0:a:0", "-vn", "-sn", "-dn",
            "-af", "ashowinfo,aresample=16000:async=1", "-ac", "1", "-f", "f32le", "pipe:1"])
        {
            info.ArgumentList.Add(argument);
        }

        return new ChannelSound(Process.Start(info) ?? throw new InvalidOperationException("ffmpeg didn't start."));
    }

    /// <summary>When the sound starts, by the channel's clock. Null when there is none.</summary>
    public async Task<double?> FirstAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _first.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public Task<(double Start, float[] Samples, double End)?> ReadAsync(double from, CancellationToken cancellationToken)
    {
        lock (_parts)
        {
            if (!_parts.TryDequeue(out var samples))
            {
                return Task.FromResult<(double, float[], double)?>(null);
            }

            var start = _next;
            _next += samples.Length / (double)SpeechEngine.SampleRate;
            return Task.FromResult<(double, float[], double)?>((start, samples, _next));
        }
    }

    public void Dispose()
    {
        try
        {
            _process.Kill(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It had already stopped.
        }
    }

    /// <summary>ffmpeg says for every bit of sound when it is.</summary>
    private async Task TimesAsync()
    {
        double? last = null;
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var place = line.IndexOf("pts_time:", StringComparison.Ordinal);
                if (place < 0 || !double.TryParse(line[(place + 9)..].Split(' ')[0], CultureInfo.InvariantCulture, out var time))
                {
                    continue;
                }

                Jumped |= last is { } before && Math.Abs(time - before) > 5;
                last = time;
                if (!_first.Task.IsCompleted)
                {
                    lock (_parts)
                    {
                        _next = Edge = time;
                    }

                    _first.TrySetResult(time);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Stopped.
        }

        _first.TrySetResult(null);
    }

    private async Task SoundAsync()
    {
        try
        {
            var bytes = new byte[(int)(Part * SpeechEngine.SampleRate) * 4];
            while (true)
            {
                var count = await _process.StandardOutput.BaseStream.ReadAtLeastAsync(bytes, bytes.Length, false).ConfigureAwait(false);
                var samples = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(0, count / 4 * 4)).ToArray();
                await _first.Task.ConfigureAwait(false);
                lock (_parts)
                {
                    if (samples.Length > 0)
                    {
                        _parts.Enqueue(samples);
                        Edge += samples.Length / (double)SpeechEngine.SampleRate;
                    }
                }

                if (count < bytes.Length)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Stopped.
        }

        _over = true;
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
        finally
        {
            _process.Dispose();
        }
    }
}
