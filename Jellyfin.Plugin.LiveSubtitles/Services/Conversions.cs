using System.Collections.Concurrent;
using System.Diagnostics;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dlna;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>
/// Knows which videos Jellyfin converts to burn subtitles in. Someone who switches from those to Live Subtitles doesn't need
/// that any more, but it can go on for a minute and keep the graphics card fully busy.
/// </summary>
public sealed class Conversions(ILogger<Conversions> logger)
{
    /// <summary>How long the player gets to end the old one itself.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    private readonly ConcurrentDictionary<TranscodingJob, bool> _jobs = new();

    /// <summary>Remembers a conversion that Jellyfin starts.</summary>
    public async Task<TranscodingJob> AddAsync(Task<TranscodingJob> starting, StreamState state)
    {
        foreach (var old in _jobs.Keys.Where(j => j.HasExited).ToList())
        {
            _jobs.TryRemove(old, out _);
        }

        var burned = state.SubtitleStream is not null && state.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode;
        var job = await starting.ConfigureAwait(false);
        _jobs[job] = burned;
        return job;
    }

    /// <summary>Ends what this device had converted of this video with subtitles in the picture. Nobody else's is touched.</summary>
    /// <param name="transcodes">Jellyfin's converter.</param>
    /// <param name="device">The device that now wants Live Subtitles.</param>
    /// <param name="path">The video.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task EndOldAsync(ITranscodeManager transcodes, string device, string path, CancellationToken cancellationToken)
    {
        List<TranscodingJob> Old() => _jobs.Where(j => j.Value && !j.Key.HasExited && j.Key.DeviceId == device && j.Key.MediaSource?.Path == path).Select(j => j.Key).ToList();
        var began = Stopwatch.GetTimestamp();
        while (Old().Count > 0 && Stopwatch.GetElapsedTime(began) < Patience)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        foreach (var session in Old().Select(j => j.PlaySessionId).Distinct().ToList())
        {
            // Jellyfin ends everything of a session, so not when the video without subtitles belongs to it too.
            if (!string.IsNullOrEmpty(session) && !_jobs.Any(j => !j.Value && !j.Key.HasExited && j.Key.PlaySessionId == session))
            {
                logger.LogInformation("Ending the conversion with burned-in subtitles that isn't needed any more");
                await transcodes.KillTranscodingJobs(device, session, _ => true).ConfigureAwait(false);
            }
        }

        while (Old().Count > 0 && Stopwatch.GetElapsedTime(began) < Patience * 2)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }
}
