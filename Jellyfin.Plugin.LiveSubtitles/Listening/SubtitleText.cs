using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.LiveSubtitles.Listening;

/// <summary>Writes lines the way subtitle files have them.</summary>
public static class SubtitleText
{
    /// <summary>The first so many of these lines as SubRip or WebVTT.</summary>
    /// <param name="lines">The lines, in order.</param>
    /// <param name="count">How many to write. The one after them is only looked at.</param>
    /// <param name="web">WebVTT, without its header.</param>
    /// <param name="number">The number of the last one that was written.</param>
    public static string Write(IReadOnlyList<Line> lines, int count, bool web, ref int number)
    {
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            // Never two at the same time.
            var end = i + 1 < lines.Count ? Math.Min(lines[i].End, lines[i + 1].Start) : lines[i].End;
            if (end > lines[i].Start + 0.01)
            {
                text.Append(CultureInfo.InvariantCulture, $"{++number}\n{Time(lines[i].Start, web)} --> {Time(end, web)}\n{lines[i].Text.Replace('<', '‹').Replace('>', '›')}\n\n");
            }
        }

        return text.ToString();
    }

    private static string Time(double seconds, bool web)
        => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(web ? @"hh\:mm\:ss\.fff" : @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
}
