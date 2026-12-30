using System.Security.Claims;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.LiveSubtitles.Listening;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>What someone would get for a video.</summary>
/// <param name="Offer">Whether to offer it. Real subtitles in their language are better.</param>
/// <param name="Spoken">The name of the language that these would be in, when it's another one than they want.</param>
/// <param name="Into">The name of the language that these would be translated to, or null when they wouldn't.</param>
public sealed record Choice(bool Offer, string? Spoken, string? Into);

/// <summary>Whether someone needs subtitles from the sound, and in which language.</summary>
public sealed partial class Wanted(Listener listener, IUserManager users, ILocalizationManager languages, IServerConfigurationManager server, Synced synced)
{
    [GeneratedRegex(@"\b(forced|signs?|songs?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Parts();

    /// <summary>The signed-in user of a request, or null.</summary>
    public static Guid? UserOf(ClaimsPrincipal user) => Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// The language to translate to for this person: the preferred subtitle language in their Jellyfin settings, or else the
    /// server's own language. Null when translating is off or isn't possible.
    /// </summary>
    public string? Language(Guid? user)
        => Translator.On && (listener.Code(Preferred(user)) ?? listener.Code(server.Configuration.PreferredMetadataLanguage)) is { } code && Translator.NameOf(code) is not null ? code : null;

    /// <summary>
    /// What this person would get. When the setting is on, it's only offered if the video has no subtitles in the language that
    /// they want: the one above or, without translating, the one from their settings or else the one that is spoken. Forced
    /// ones, which only have a few lines, don't count. Another setting leaves out those that Subtitle Fixer hasn't synced.
    /// </summary>
    /// <param name="user">Who wants to watch.</param>
    /// <param name="source">The video.</param>
    /// <param name="audio">The number of the sound that is played, if that's known.</param>
    public Choice For(Guid? user, MediaSourceInfo source, int? audio)
    {
        var voices = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal).ToList();
        var sound = (voices.FirstOrDefault(s => s.Index == audio) ?? voices.FirstOrDefault(s => s.IsDefault) ?? voices.FirstOrDefault())?.Language;
        var heard = listener.Code(sound);
        var into = Language(user);
        var wanted = listener.Code(Preferred(user)) ?? into ?? heard;
        var translated = Translator.Can(heard, into);
        var settings = Plugin.Instance?.Configuration;
        var offer = settings?.OnlyWhenMissing != true
            || !source.MediaStreams.Any(s => s.Type == MediaStreamType.Subtitle && !Apps.AppTrack.Is(s) && !OnlyPart(s) && (wanted is null || listener.Code(s.Language) == wanted)
                && (!settings.OnlySyncedCount || synced.Is(source, s)));
        return new Choice(
            offer,
            heard is not null && heard != wanted && !translated ? (languages.FindLanguageInfo(sound!)?.DisplayName ?? sound)!.Split(';')[0] : null,
            translated ? Translator.NameOf(into) : null);
    }

    private string? Preferred(Guid? user) => user is { } id ? users.GetUserById(id)?.SubtitleLanguagePreference : null;

    private static bool OnlyPart(MediaStream subtitle) => subtitle.IsForced || (subtitle.Title is { } title && Parts().IsMatch(title));
}
