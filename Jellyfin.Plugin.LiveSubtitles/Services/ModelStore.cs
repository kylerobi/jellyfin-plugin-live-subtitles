using System.Security.Cryptography;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whisper.net;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>A speech-to-text model that understands about 100 languages.</summary>
/// <param name="Id">Its name in the settings.</param>
/// <param name="Megabytes">Download size.</param>
/// <param name="Sha1">Checksum published by whisper.cpp.</param>
/// <param name="Heads">Preset for exact word times.</param>
public sealed record SpeechModel(string Id, int Megabytes, string Sha1, WhisperAlignmentHeadsPreset Heads);

/// <summary>Downloads the speech model the first time it's needed and keeps it in the plugin's data folder.</summary>
public sealed class ModelStore(IHttpClientFactory http, IHostApplicationLifetime lifetime, ILogger<ModelStore> logger)
{
    public static readonly SpeechModel[] Models =
    [
        new("tiny", 75, "bd577a113a864445d4c299885e0cb97d4ba92b5f", WhisperAlignmentHeadsPreset.Tiny),
        new("base", 142, "465707469ff3a37a2b9b8d8f89f2f99de7299dac", WhisperAlignmentHeadsPreset.Base),
        new("small", 466, "55356645c2b361a969dfd0ef2c5a50d530afd8d5", WhisperAlignmentHeadsPreset.Small)
    ];

    private readonly Lock _lock = new();
    private (string Id, Task<string> Task)? _download;

    /// <summary>Gets the download progress from 0 to 1, or null when nothing is downloading.</summary>
    public double? Progress { get; private set; }

    /// <summary>Gets why the last download failed, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Gets the model to use. Automatic takes one that is there already, if it's good enough, before it downloads one.</summary>
    public static SpeechModel Chosen => Models.FirstOrDefault(m => m.Id == Plugin.Instance?.Configuration.Model)
        ?? (Find(Models[1]) is null && Find(Models[2]) is not null ? Models[2] : Models[1]);

    /// <summary>The model's file here or, so it isn't downloaded twice, in Subtitle Timing Fix's folder. Null when it's in neither.</summary>
    public static string? Find(SpeechModel model) => new[] { PathOf(model), OtherPathOf(model) }.FirstOrDefault(File.Exists);

    /// <summary>Whether it's the file of Subtitle Timing Fix that is used.</summary>
    public static bool IsShared(SpeechModel model) => Find(model) == OtherPathOf(model);

    public static string FileName(SpeechModel model) => $"ggml-{model.Id}.bin";

    private static string PathOf(SpeechModel model) => Path.Combine(Plugin.DataFolder, "models", FileName(model));

    private static string OtherPathOf(SpeechModel model) => Path.Combine(Path.GetDirectoryName(Plugin.DataFolder)!, "SubtitleTimingFix", "models", FileName(model));

    /// <summary>
    /// The model's file, downloaded first if needed. The download carries on when whoever asked for it stops waiting.
    /// </summary>
    public Task<string> Start(SpeechModel model)
    {
        var path = PathOf(model);
        lock (_lock)
        {
            if (Find(model) is { } there)
            {
                return Task.FromResult(there);
            }

            if (_download is { Task.IsCompleted: false } running)
            {
                if (running.Id == model.Id)
                {
                    return running.Task;
                }

                var next = AfterAsync(running.Task, model, path);
                _download = (model.Id, next);
                return next;
            }

            var task = Task.Run(() => DownloadAsync(model, path, lifetime.ApplicationStopping));
            _ = task.ContinueWith(t => t.Exception, TaskScheduler.Default); // shown on the settings page through Error
            _download = (model.Id, task);
            return task;
        }
    }

    private async Task<string> AfterAsync(Task before, SpeechModel model, string path)
    {
        await before.ContinueWith(t => t.Exception, TaskScheduler.Default).ConfigureAwait(false);
        return await DownloadAsync(model, path, lifetime.ApplicationStopping).ConfigureAwait(false);
    }

    private async Task<string> DownloadAsync(SpeechModel model, string path, CancellationToken cancellationToken)
    {
        Error = null;
        Progress = 0;
        // Subtitle Timing Fix may be downloading the same model right now.
        while (new FileInfo(OtherPathOf(model) + ".part") is { Exists: true } other && DateTime.UtcNow - other.LastWriteTimeUtc < TimeSpan.FromMinutes(1))
        {
            Progress = Math.Min(1, other.Length / (model.Megabytes * 1048576.0));
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        if (Find(model) is { } there)
        {
            Progress = null;
            return there;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var origin = Environment.GetEnvironmentVariable("LIVESUBTITLES_TEST_MODELS") ?? "https://huggingface.co/ggerganov/whisper.cpp/resolve/main";
        try
        {
            logger.LogInformation("Downloading the {Model} speech model ({Size} MB)", model.Id, model.Megabytes);
            using var client = http.CreateClient(NamedClient.Default);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            await DownloadAsync(client, $"{origin}/ggml-{model.Id}.bin", path, model.Megabytes * 1_000_000L, hash, model.Sha1, p => Progress = p, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Error = "The speech model couldn't be downloaded from huggingface.co.";
            logger.LogError(ex, "Couldn't download the {Model} speech model", model.Id);
            throw new IOException(Error, ex);
        }
        finally
        {
            Progress = null;
        }
    }

    /// <summary>Downloads a model next to where it belongs, and only puts it there when it's whole.</summary>
    /// <param name="client">What to download with.</param>
    /// <param name="address">Where it is.</param>
    /// <param name="path">Where it belongs.</param>
    /// <param name="expected">About how many bytes it has, in case the server doesn't say.</param>
    /// <param name="hash">The kind of checksum.</param>
    /// <param name="checksum">What the checksum has to be.</param>
    /// <param name="progress">Told how far it is, from 0 to 1.</param>
    /// <param name="cancellationToken">Stops it.</param>
    internal static async Task DownloadAsync(HttpClient client, string address, string path, long expected, IncrementalHash hash, string checksum, Action<double> progress, CancellationToken cancellationToken)
    {
        var partial = path + ".part";
        client.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? expected;
            var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var target = File.Create(partial);
                await using (target.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 17];
                    long done = 0;
                    while (true)
                    {
                        // A connection that stays silent for a minute is dead.
                        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        stalled.CancelAfter(TimeSpan.FromMinutes(1));
                        var read = await source.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        done += read;
                        progress(Math.Min(1, (double)done / total));
                    }
                }
            }

            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), checksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The downloaded model is damaged.");
            }

            File.Move(partial, path, true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }
}
