using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>Whether the graphics card may be used. A crash in its driver takes Jellyfin down with it, so after one it's left alone.</summary>
public sealed class GpuChoice(ILogger<GpuChoice> logger) : IHostedService
{
    private static string ProblemPath => Path.Combine(Plugin.DataFolder, "gpu-problem");

    /// <summary>There while the graphics card is being used, so a driver crash that takes Jellyfin down is noticed after the restart.</summary>
    private static string BusyPath => Path.Combine(Plugin.DataFolder, "gpu-busy");

    /// <summary>Gets why the graphics card isn't used any more, or null.</summary>
    public static string? Problem => File.Exists(ProblemPath) ? File.ReadAllText(ProblemPath) : null;

    /// <summary>Whether to use the graphics card, if there is one.</summary>
    public static bool MayUseGpu() => Plugin.Instance?.Configuration.Processor != "cpu" && Problem is null;

    /// <summary>Looks for a sign that Jellyfin crashed, before anything uses the graphics card again.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (File.Exists(BusyPath))
            {
                Write("Jellyfin stopped while the graphics card was in use, so the processor is used from now on.");
                File.Delete(BusyPath);
                logger.LogWarning("Jellyfin stopped while the graphics card was in use. Live Subtitles uses the processor from now on");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Couldn't check whether the graphics card crashed"); // must not keep Jellyfin from starting
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public static void Write(string problem)
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(ProblemPath, problem);
    }

    /// <summary>Forgets the problem, to try the graphics card again.</summary>
    public static void Reset()
    {
        File.Delete(ProblemPath);
        File.Delete(BusyPath);
    }

    public static void MarkBusy()
    {
        Directory.CreateDirectory(Plugin.DataFolder);
        File.WriteAllText(BusyPath, string.Empty);
    }

    public static void ClearBusy() => File.Delete(BusyPath);
}
