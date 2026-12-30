using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>
/// Makes Jellyfin create its converter while it starts. The converter empties the folder for converted videos when it's created,
/// and Jellyfin only creates it when it's first needed. For an app that is after it has opened a channel, whose sound and video
/// are in that folder, so the first channel after a restart wouldn't play.
/// </summary>
/// <param name="converter">Asking for it is enough.</param>
public sealed class EarlyStart(ITranscodeManager converter) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(converter);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
