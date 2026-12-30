using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>
/// Keeps what was heard in movies and shows, so the same sound isn't listened to twice. Everyone who watches the same one at the
/// same time shares it. Once all of it was heard, there's a normal subtitle file as well.
/// </summary>
public sealed class KeptStore : IHostedService
{
    private readonly ILogger<KeptStore> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (Transcript Transcript, int Users)> _used = [];

    /// <summary>The ones that are complete, so listing a library's subtitles doesn't read any files.</summary>
    private readonly ConcurrentDictionary<string, (Mark Of, string? Language)> _complete = new();

    public KeptStore(ILogger<KeptStore> logger)
    {
        _logger = logger;
    }

    /// <summary>What makes it the same sound: the file as it was, and the speech model.</summary>
    private sealed record Mark(string Path, long Size, long Modified, string Model);

    /// <summary>What is on the disk.</summary>
    private sealed record Saved(Mark Of, string? Language, double? Finish, double[][] Parts, Line[] Lines);

    private static string Folder => Path.Combine(Plugin.DataFolder, "kept");

    private static bool On => Plugin.Instance?.Configuration.Keep == true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(TidyUp, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            foreach (var (transcript, _) in _used.Values)
            {
                SaveNow(transcript);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>What was heard before in this file, or an empty one. Give it back with <see cref="Release"/>.</summary>
    /// <param name="path">The movie or episode.</param>
    /// <param name="stream">ffmpeg's number of its sound.</param>
    /// <param name="to">The language of a translation of it, or null for the words as they were said.</param>
    public Transcript Take(string path, int stream, string? to = null)
    {
        if (!On || MarkOf(path) is not { } mark)
        {
            return new Transcript();
        }

        var key = Key(path, stream, to);
        lock (_lock)
        {
            if (_used.TryGetValue(key, out var used) && used.Transcript.Of is Mark of && Fits(of, mark))
            {
                _used[key] = (used.Transcript, used.Users + 1);
                return used.Transcript;
            }

            var saved = Read(key);
            var transcript = saved is not null && Fits(saved.Of, mark)
                ? new Transcript(saved.Lines, saved.Parts.Select(p => (p[0], p[1])), saved.Finish, saved.Language) { Key = key, Of = saved.Of }
                : new Transcript { Key = key, Of = mark };
            _used[key] = (transcript, 1);
            return transcript;
        }
    }

    /// <summary>Saves it, and says whether nobody else is using it.</summary>
    public bool Release(Transcript transcript)
    {
        lock (_lock)
        {
            if (transcript.Key is not { } key || !_used.TryGetValue(key, out var used) || used.Transcript != transcript)
            {
                return false;
            }

            SaveNow(transcript);
            if (used.Users > 1)
            {
                _used[key] = (transcript, used.Users - 1);
                return false;
            }

            _used.Remove(key);
            return true;
        }
    }

    public void Save(Transcript transcript)
    {
        lock (_lock)
        {
            SaveNow(transcript);
        }
    }

    /// <summary>The subtitle file of a movie or episode of which everything was heard, or null.</summary>
    /// <param name="path">The movie or episode.</param>
    /// <param name="stream">ffmpeg's number of its sound.</param>
    /// <param name="spoken">Two-letter code of the language that is spoken, if the file says so.</param>
    /// <param name="to">Two-letter code of the language that the person wants it in, or null for the one that is spoken.</param>
    public string? Finished(string path, int stream, string? spoken, string? to)
    {
        var heard = Finished(Key(path, stream, null), path);
        return !Translator.Can(spoken ?? heard?.Language, to) ? heard is { } said ? said.File : null
            : Finished(Key(path, stream, to), path) is { } translated ? translated.File : null;
    }

    private (string File, string? Language)? Finished(string key, string path)
        => On && _complete.TryGetValue(key, out var found) && MarkOf(path) is { } mark && Fits(found.Of, mark) && File.Exists(PathOf(key, "srt")) ? (PathOf(key, "srt"), found.Language) : null;

    /// <summary>How many there are, and how much space they take.</summary>
    public (int Count, long Bytes) Size()
    {
        try
        {
            var files = new DirectoryInfo(Folder).GetFiles();
            return (files.Count(f => f.Extension == ".json"), files.Sum(f => f.Length));
        }
        catch (IOException)
        {
            return (0, 0);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var (transcript, _) in _used.Values)
            {
                transcript.Key = null; // whoever is watching keeps what they have, but it isn't saved again
            }

            _used.Clear();
            _complete.Clear();
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, true);
            }
        }
    }

    private static string Key(string path, int stream, string? to)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{to}{stream}/{path}"))))[..32];

    private static string PathOf(string key, string kind) => Path.Combine(Folder, $"{key}.{kind}");

    private static Mark? MarkOf(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new Mark(path, file.Length, file.LastWriteTimeUtc.Ticks, ModelStore.Chosen.Id) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether it's the same file, and wasn't heard with a simpler speech model than the one chosen now.</summary>
    private static bool Fits(Mark kept, Mark now)
        => kept.Path == now.Path && kept.Size == now.Size && kept.Modified == now.Modified && Rank(kept.Model) >= Rank(now.Model);

    private static int Rank(string model) => Array.FindIndex(ModelStore.Models, m => m.Id == model);

    private Saved? Read(string key)
    {
        try
        {
            using var stream = File.OpenRead(PathOf(key, "json"));
            return JsonSerializer.Deserialize<Saved>(stream) is { Of: not null, Parts: { } parts, Lines: { } lines } saved && parts.All(p => p is { Length: 2 }) && lines.All(l => l?.Text is not null) ? saved : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Kept Live Subtitles can't be read, so they're made again");
            return null;
        }
    }

    private void SaveNow(Transcript transcript)
    {
        if (transcript is not { Key: { } key, Of: Mark of, Same: false } || !On || !transcript.TakeChanged())
        {
            return;
        }

        try
        {
            // The file may have been replaced while someone was watching the old one.
            if (MarkOf(of.Path) is not { } now || now.Size != of.Size || now.Modified != of.Modified)
            {
                return;
            }

            var (lines, parts) = transcript.Everything();
            Directory.CreateDirectory(Folder);
            Write(PathOf(key, "json"), JsonSerializer.Serialize(new Saved(of, transcript.Language, transcript.Finish < double.MaxValue ? transcript.Finish : null, parts.Select(p => new[] { p.From, p.To }).ToArray(), [.. lines])));
            if (transcript.Complete && lines.Count > 0)
            {
                Write(PathOf(key, "srt"), Srt(lines));
                _complete[key] = (of, transcript.Language);
            }
            else
            {
                _complete.TryRemove(key, out _);
                File.Delete(PathOf(key, "srt"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Live Subtitles couldn't be kept");
        }
    }

    private static void Write(string path, string text)
    {
        File.WriteAllText(path + ".new", text);
        File.Move(path + ".new", path, true);
    }

    private static string Srt(IReadOnlyList<Line> lines)
    {
        var number = 0;
        return SubtitleText.Write(lines, lines.Count, false, ref number);
    }

    /// <summary>Finds the complete ones, and removes those of files that are gone.</summary>
    private void TidyUp()
    {
        try
        {
            if (!Directory.Exists(Folder))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(Folder, "*.json"))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                lock (_lock)
                {
                    if (_used.ContainsKey(key))
                    {
                        continue;
                    }

                    var saved = Read(key);

                    // A missing folder can also be a disk that isn't there at the moment.
                    if (saved is null || (!File.Exists(saved.Of.Path) && (Directory.Exists(Path.GetDirectoryName(saved.Of.Path)) || File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-90))))
                    {
                        File.Delete(file);
                        File.Delete(PathOf(key, "srt"));
                    }
                    else if (File.Exists(PathOf(key, "srt")))
                    {
                        _complete[key] = (saved.Of, saved.Language);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't look through the kept Live Subtitles");
        }
    }
}
