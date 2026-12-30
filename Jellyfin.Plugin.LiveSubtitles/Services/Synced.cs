using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>
/// Which subtitles the plugin Subtitle Fixer has already synced: it found them on time, or it or an administrator moved them. It
/// reads the two lists in that plugin's data folder. Without that plugin nothing is synced.
/// </summary>
public sealed class Synced(ILogger<Synced> logger)
{
    private readonly Lock _lock = new();
    private (DateTime Time, Dictionary<string, long> Files) _checked = (default, []);
    private (DateTime Time, History List) _history = (default, new());

    // That plugin's folder kept its first name.
    private static string Folder => Path.Combine(Path.GetDirectoryName(Plugin.DataFolder)!, "SubtitleTimingFix");

    /// <summary>How many subtitles are known. For the settings page.</summary>
    public int Count
    {
        get
        {
            var (files, history) = Read();
            return files.Keys.Concat(history.Moved.Keys).Concat(history.ByHand).Except(history.Failed).Distinct().Count();
        }
    }

    public bool Is(MediaSourceInfo source, MediaStream subtitle)
    {
        var (files, history) = Read();

        // The names that plugin uses: a subtitle file by its path, one inside a video by its number there.
        var number = source.MediaStreams.Count(s => !s.IsExternal && s.Index < subtitle.Index);
        var file = subtitle.IsExternal ? subtitle.Path : source.Path;
        var name = subtitle.IsExternal ? subtitle.Path : $"{source.Path}#{number}";
        if (string.IsNullOrEmpty(file) || history.Failed.Contains(subtitle.IsExternal ? file : $"{source.Id}/{number}"))
        {
            return false;
        }

        try
        {
            // Another file under the same name hasn't been synced.
            return File.Exists(file)
                && ((files.TryGetValue(name, out var time) && time == File.GetLastWriteTimeUtc(file).Ticks)
                    || history.ByHand.Contains(name)
                    || (subtitle.IsExternal && history.Moved.TryGetValue(file, out var written) && written == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private (Dictionary<string, long> Files, History List) Read()
    {
        lock (_lock)
        {
            _checked = Load("checked.json", _checked, json => JsonSerializer.Deserialize<Dictionary<string, long>>(json) ?? []);
            _history = Load("history.json", _history, json =>
            {
                var state = JsonSerializer.Deserialize<State>(json);
                var list = new History { ByHand = state?.ByHand ?? [] };
                foreach (var change in state?.Changes ?? [])
                {
                    // The newest is last.
                    if (change.Path is null)
                    {
                        continue;
                    }

                    list.Moved.Remove(change.Path);
                    if (!change.Deleted && change.Written is not null)
                    {
                        list.Moved[change.Path] = change.Written;
                    }
                }

                // A key is video/version/file, or a number instead of the file for one inside the video.
                foreach (var parts in (state?.Failures ?? []).Select(f => f.Key?.Split('/', 3)).Where(p => p?.Length == 3))
                {
                    list.Failed.Add(int.TryParse(parts![2], out _) ? $"{parts[1]}/{parts[2]}" : parts[2]);
                }

                return list;
            });
            return (_checked.Files, _history.List);
        }
    }

    private (DateTime Time, T Value) Load<T>(string name, (DateTime Time, T Value) before, Func<string, T> read)
        where T : new()
    {
        var path = Path.Combine(Folder, name);
        var time = File.GetLastWriteTimeUtc(path); // a fixed old date when there's no file
        if (time == before.Time)
        {
            return before;
        }

        try
        {
            return (time, File.Exists(path) ? read(File.ReadAllText(path)) : new T());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Couldn't read Subtitle Fixer's {Name}", name);
            return (time, new T());
        }
    }

    private sealed class History
    {
        public Dictionary<string, string> Moved { get; } = [];

        public HashSet<string> ByHand { get; init; } = [];

        public HashSet<string> Failed { get; } = [];
    }

    private sealed record State(List<Change>? Changes, List<Failure>? Failures, HashSet<string>? ByHand);

    private sealed record Change(string? Path, string? Written, bool Deleted);

    private sealed record Failure(string? Key);
}
