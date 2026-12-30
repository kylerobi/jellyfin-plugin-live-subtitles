using System.Security.Claims;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>Whether someone needs subtitles from the sound. Real ones in their language are better, so then these aren't offered.</summary>
public sealed partial class Wanted(Listener listener, IUserManager users, ILocalizationManager languages)
{
    [GeneratedRegex(@"\b(forced|signs?|songs?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Parts();

    /// <summary>
    /// Whether to offer them: when the setting is on, only if the video has no subtitles in the language that this person wants: the one from their Jellyfin settings, or else
    /// the one that is spoken. Forced ones, which only have a few lines, don't count.
    /// </summary>
    /// <param name="user">Who wants to watch.</param>
    /// <param name="source">The video.</param>
    /// <param name="audio">The number of the sound that is played, if that's known.</param>
    /// <param name="spoken">The language that these would be in, when it's another one than they want.</param>
    public bool Missing(ClaimsPrincipal user, MediaSourceInfo source, int? audio, out string? spoken)
    {
        var voices = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var sound = (voices.FirstOrDefault(s => s.Index == audio) ?? voices.FirstOrDefault(s => s.IsDefault) ?? voices.FirstOrDefault())?.Language;
        var heard = listener.Code(sound);
        var wanted = listener.Code(Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var id) ? users.GetUserById(id)?.SubtitleLanguagePreference : null) ?? heard;
        spoken = heard is not null && heard != wanted ? languages.FindLanguageInfo(sound!)?.DisplayName ?? sound : null;
        return Plugin.Instance?.Configuration.OnlyWhenMissing != true || !source.MediaStreams.Any(s => s.Type == MediaStreamType.Subtitle && !Apps.AppTrack.Is(s) && !OnlyPart(s) && (wanted is null || listener.Code(s.Language) == wanted));
    }

    private static bool OnlyPart(MediaStream subtitle) => subtitle.IsForced || (subtitle.Title is { } title && Parts().IsMatch(title));
}
