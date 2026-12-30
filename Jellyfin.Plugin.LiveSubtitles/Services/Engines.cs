namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>Makes speech engines the way the settings say.</summary>
public static class Engines
{
    private static readonly Lock First = new();

    internal static string LibraryFolder => Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!;

    internal static int Threads => Plugin.Instance?.Configuration.Threads is > 0 and var chosen
        ? Math.Min(chosen, Environment.ProcessorCount)
        : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <param name="model">The speech model's file.</param>
    /// <param name="wantGpu">Use the graphics card if there is one that works.</param>
    /// <param name="onGpu">Whether it does.</param>
    public static SpeechEngine Make(string model, bool wantGpu, out bool onGpu)
    {
        lock (First)
        {
            if (!SpeechEngine.Loaded)
            {
                // The first one also loads the graphics drivers, which is where a bad one would crash.
                SpeechEngine.AllowGpu = GpuChoice.MayUseGpu();
                SpeechEngine.GpuInUse = busy => (busy ? (Action)GpuChoice.MarkBusy : GpuChoice.ClearBusy)();
                if (SpeechEngine.AllowGpu)
                {
                    GpuChoice.MarkBusy();
                }

                try
                {
                    Engine(null, false).Dispose();
                }
                finally
                {
                    GpuChoice.ClearBusy();
                }
            }
        }

        onGpu = wantGpu && SpeechEngine.GpuFound;
        return Engine(model, onGpu);
    }

    private static SpeechEngine Engine(string? model, bool useGpu)
        => new(VoiceModel(), model, HeadsOf(model), Threads, useGpu, LibraryFolder);

    private static Whisper.net.WhisperAlignmentHeadsPreset HeadsOf(string? path)
        => (ModelStore.Models.FirstOrDefault(m => Path.GetFileName(path) == ModelStore.FileName(m)) ?? ModelStore.Models[1]).Heads;

    /// <summary>The voice detector's file, taken out of the plugin the first time.</summary>
    private static string VoiceModel()
    {
        const string Name = "silero-v6.2.0.bin";
        var path = Path.Combine(Plugin.DataFolder, "models", Name);
        if (File.Exists(path))
        {
            return path;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var source = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.{Name}")!;
        using (var target = File.Create(path + ".part"))
        {
            source.CopyTo(target);
        }

        File.Move(path + ".part", path, true);
        return path;
    }
}
