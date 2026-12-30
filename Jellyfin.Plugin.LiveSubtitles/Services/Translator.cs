using System.Diagnostics;
using System.Security.Cryptography;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>Why nothing can be translated, in words for the person who asked for it.</summary>
public sealed class TranslationException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Translates text with a language model that runs on the processor, so it doesn't take turns with the speech model on the
/// graphics card. The model is downloaded the first time it's needed and leaves the memory a while after its last use.
/// </summary>
public sealed class Translator(IHttpClientFactory http, IHostApplicationLifetime lifetime, ILogger<Translator> logger) : IDisposable
{
    public const int Megabytes = 1286;

    private const long Size = 1348432160;
    private const string FileName = "Hy-MT3-1.8B-Q4_K_M.gguf";
    private const string Sha256 = "bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942";
    private const string Origin = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/02969629feae5b30a9c084179517a5de188f8862";

    /// <summary>What it needs to work, in bytes. Without that much free memory the system might end Jellyfin.</summary>
    private const long Needed = 2_300_000_000;

    /// <summary>The languages that both this model and the speech model know, by the speech model's codes.</summary>
    private static readonly Dictionary<string, string> Languages = new()
    {
        ["af"] = "Afrikaans", ["ar"] = "Arabic", ["az"] = "Azerbaijani", ["ba"] = "Bashkir", ["be"] = "Belarusian", ["bg"] = "Bulgarian", ["bn"] = "Bengali",
        ["bo"] = "Tibetan", ["ca"] = "Catalan", ["cs"] = "Czech", ["cy"] = "Welsh", ["da"] = "Danish", ["de"] = "German", ["el"] = "Greek", ["en"] = "English",
        ["es"] = "Spanish", ["et"] = "Estonian", ["eu"] = "Basque", ["fa"] = "Persian", ["fi"] = "Finnish", ["fr"] = "French", ["gl"] = "Galician", ["gu"] = "Gujarati",
        ["he"] = "Hebrew", ["hi"] = "Hindi", ["hr"] = "Croatian", ["ht"] = "Haitian Creole", ["hu"] = "Hungarian", ["hy"] = "Armenian", ["id"] = "Indonesian",
        ["is"] = "Icelandic", ["it"] = "Italian", ["ja"] = "Japanese", ["ka"] = "Georgian", ["kk"] = "Kazakh", ["km"] = "Khmer", ["kn"] = "Kannada", ["ko"] = "Korean",
        ["lb"] = "Luxembourgish", ["lo"] = "Lao", ["lt"] = "Lithuanian", ["lv"] = "Latvian", ["mg"] = "Malagasy", ["mk"] = "Macedonian", ["ml"] = "Malayalam",
        ["mn"] = "Mongolian", ["mr"] = "Marathi", ["ms"] = "Malay", ["mt"] = "Maltese", ["my"] = "Burmese", ["ne"] = "Nepali", ["nl"] = "Dutch", ["nn"] = "Norwegian Nynorsk",
        ["no"] = "Norwegian Bokmål", ["pa"] = "Punjabi", ["pl"] = "Polish", ["ps"] = "Pashto", ["pt"] = "Portuguese", ["ro"] = "Romanian", ["ru"] = "Russian",
        ["sd"] = "Sindhi", ["si"] = "Sinhala", ["sk"] = "Slovak", ["sl"] = "Slovenian", ["so"] = "Somali", ["sq"] = "Albanian", ["sr"] = "Serbian", ["su"] = "Sundanese",
        ["sv"] = "Swedish", ["sw"] = "Swahili", ["ta"] = "Tamil", ["te"] = "Telugu", ["tg"] = "Tajik", ["th"] = "Thai", ["tk"] = "Turkmen", ["tl"] = "Filipino",
        ["tr"] = "Turkish", ["tt"] = "Tatar", ["uk"] = "Ukrainian", ["ur"] = "Urdu", ["uz"] = "Uzbek", ["vi"] = "Vietnamese", ["yi"] = "Yiddish", ["zh"] = "Chinese"
    };

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private Task<string>? _download;
    private LanguageModel? _model;
    private long _used;

    /// <summary>Gets a value indicating whether this server can do it.</summary>
    public static bool Supported => SpeechEngine.Supported && LanguageModel.Supported;

    /// <summary>Gets a value indicating whether it's turned on and this server can do it.</summary>
    public static bool On => Plugin.Instance?.Configuration.Translate == true && Supported;

    /// <summary>Gets the download progress from 0 to 1, or null when nothing is downloading.</summary>
    public double? Progress { get; private set; }

    /// <summary>Gets why the last download failed, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Gets a value indicating whether the model was downloaded.</summary>
    public static bool Ready => File.Exists(ModelPath);

    private static string ModelPath => Path.Combine(Plugin.DataFolder, "models", FileName);

    /// <summary>There from before the model is loaded until its first answer. When Jellyfin starts and it's still there, that went very wrong.</summary>
    private static string TryingPath => Path.Combine(Plugin.DataFolder, "translation-busy");

    /// <summary>Gets a value indicating whether Jellyfin stopped the last time that the model was loaded.</summary>
    public static bool Crashed => File.Exists(TryingPath) && File.GetLastWriteTimeUtc(TryingPath) < Process.GetCurrentProcess().StartTime.ToUniversalTime();

    /// <summary>The English name of a language it can translate, or null.</summary>
    /// <param name="code">Two-letter code.</param>
    public static string? NameOf(string? code) => code is null ? null : Languages.GetValueOrDefault(code);

    /// <summary>Whether something said in one language can be translated to another.</summary>
    public static bool Can(string? from, string? to) => from != to && NameOf(from) is not null && NameOf(to) is not null;

    public static void Reset() => File.Delete(TryingPath);

    /// <summary>Downloads the model if it isn't there. That carries on when whoever asked for it stops waiting.</summary>
    public Task<string> Start()
    {
        lock (_lock)
        {
            if (_download is null or { IsCompleted: true })
            {
                _download = Ready ? Task.FromResult(ModelPath) : Task.Run(DownloadAsync);
                _ = _download.ContinueWith(t => t.Exception, TaskScheduler.Default); // shown on the settings page through Error
            }

            return _download;
        }
    }

    /// <summary>Loads the model, so the first translation doesn't take longer than others.</summary>
    /// <param name="to">Two-letter code of the language to translate to.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public Task PrepareAsync(string to, CancellationToken cancellationToken) => TranslateAsync(["OK."], to, null, cancellationToken);

    /// <summary>Translates up to <see cref="LanguageModel.AtOnce"/> texts. Null for one that doesn't work.</summary>
    /// <param name="texts">The texts, of a few sentences at most.</param>
    /// <param name="to">Two-letter code of the language to translate to.</param>
    /// <param name="needed">Asked when it's their turn: whether they're still needed. If not, there are no answers.</param>
    /// <param name="cancellationToken">Stops it.</param>
    public async Task<string?[]> TranslateAsync(IReadOnlyList<string> texts, string to, Func<bool>? needed, CancellationToken cancellationToken)
    {
        var path = await Start().WaitAsync(cancellationToken).ConfigureAwait(false);
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (needed?.Invoke() == false)
            {
                return [];
            }

            return await Task.Run(
                () =>
                {
                    var first = _model is null;
                    _model ??= Load(path);
                    try
                    {
                        var made = _model.Write(
                            $"<｜hy_begin▁of▁sentence｜><｜hy_User｜>Translate the following text into {Languages[to]}. Note that you should only output the translated result without any additional explanation:\n\n",
                            texts,
                            "<｜hy_Assistant｜>",
                            cancellationToken);
                        return made.Select((text, i) => Usable(texts[i], text)).ToArray();
                    }
                    catch (InvalidOperationException)
                    {
                        PutAway();
                        throw;
                    }
                    finally
                    {
                        if (first)
                        {
                            File.Delete(TryingPath);
                        }
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _used, Stopwatch.GetTimestamp());
            _one.Release();
        }
    }

    public void Dispose()
    {
        // Not while it's working: that would take the memory away from under it. The process ends anyway.
        if (_one.Wait(TimeSpan.FromSeconds(5)))
        {
            PutAway();
            _one.Release();
        }
    }

    private void PutAway()
    {
        _model?.Dispose();
        _model = null;
    }

    /// <summary>Null when the answer can't be a translation of this: much too long, or nothing.</summary>
    private static string? Usable(string text, string? made)
        => made?.ReplaceLineEndings(" ").Trim() is { Length: > 0 } line && line.Length <= (text.Length * 8) + 40 ? line : null;

    private LanguageModel Load(string path)
    {
        if (Crashed)
        {
            throw new TranslationException("Translating is off, because Jellyfin stopped the last time. An administrator can try it again.");
        }

        if (FreeMemory() < Needed)
        {
            throw new TranslationException("This server doesn't have enough free memory to translate at this time.");
        }

        File.WriteAllText(TryingPath, string.Empty);
        try
        {
            var watch = Stopwatch.StartNew();
            var model = new LanguageModel(path, Engines.Threads, Engines.LibraryFolder);
            logger.LogInformation("Loaded the translation model in {Seconds:0.0} seconds", watch.Elapsed.TotalSeconds);
            Volatile.Write(ref _used, Stopwatch.GetTimestamp());
            _ = Task.Run(PutAwayAsync, CancellationToken.None);
            return model;
        }
        catch (Exception ex)
        {
            File.Delete(TryingPath);
            throw new TranslationException("Translating doesn't work on this server. The details are in Jellyfin's log.", ex);
        }
    }

    /// <summary>What is left for this process, going by the system and the container's limit.</summary>
    private static long FreeMemory()
    {
        var free = long.MaxValue;
        try
        {
            if (File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith("MemAvailable:", StringComparison.Ordinal)) is { } line
                && long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out var kilobytes))
            {
                free = kilobytes * 1024;
            }

            // The newer and the older way in which a container's limit is told.
            var (most, now, old) = File.Exists("/sys/fs/cgroup/memory.max")
                ? ("/sys/fs/cgroup/memory.max", "/sys/fs/cgroup/memory.current", "/sys/fs/cgroup/memory.stat")
                : ("/sys/fs/cgroup/memory/memory.limit_in_bytes", "/sys/fs/cgroup/memory/memory.usage_in_bytes", "/sys/fs/cgroup/memory/memory.stat");
            if (File.Exists(most) && long.TryParse(File.ReadAllText(most), out var limit) && long.TryParse(File.ReadAllText(now), out var used))
            {
                // Files that were read count as used, but make room when needed.
                var files = File.ReadLines(old).FirstOrDefault(l => l.StartsWith("inactive_file ", StringComparison.Ordinal))?.Split(' ')[1];
                free = Math.Min(free, limit - used + (long.TryParse(files, out var cached) ? cached : 0));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then the system knows best.
        }

        return free;
    }

    /// <summary>Frees the memory after two minutes without work.</summary>
    private async Task PutAwayAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(Volatile.Read(ref _used)) < TimeSpan.FromMinutes(2) || !await _one.WaitAsync(0).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                PutAway();
                return;
            }
            finally
            {
                _one.Release();
            }
        }
    }

    private async Task<string> DownloadAsync()
    {
        Error = null;
        Progress = 0;
        try
        {
            logger.LogInformation("Downloading the translation model ({Size} MB)", Megabytes);
            Directory.CreateDirectory(Path.GetDirectoryName(ModelPath)!);
            if (new DriveInfo(Path.GetDirectoryName(ModelPath)!).AvailableFreeSpace < Size + 500_000_000)
            {
                throw new TranslationException($"There isn't enough free space for the translation model ({Megabytes} MB).");
            }

            using var client = http.CreateClient(NamedClient.Default);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await ModelStore.DownloadAsync(client, $"{Environment.GetEnvironmentVariable("LIVESUBTITLES_TEST_MODELS") ?? Origin}/{FileName}", ModelPath, Size, hash, Sha256, p => Progress = p, lifetime.ApplicationStopping).ConfigureAwait(false);
            return ModelPath;
        }
        catch (Exception ex) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            Error = ex is TranslationException ? ex.Message : "The translation model couldn't be downloaded from huggingface.co.";
            logger.LogError(ex, "Couldn't download the translation model");
            throw new TranslationException(Error, ex);
        }
        finally
        {
            Progress = null;
        }
    }
}
