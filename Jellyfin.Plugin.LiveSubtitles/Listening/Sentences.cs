namespace Jellyfin.Plugin.LiveSubtitles.Listening;

/// <summary>Lines that are translated together. Half a sentence can't be translated well.</summary>
/// <param name="Lines">The lines as they were said.</param>
/// <param name="To">Up to where there's nothing else, in seconds.</param>
/// <param name="Whole">Whether nothing that is still to come belongs to it.</param>
public sealed record Sentences(IReadOnlyList<Line> Lines, double To, bool Whole)
{
    private const int Longest = 180;
    private const double LongestTime = 14;

    /// <summary>Gets what they say, on one line.</summary>
    public string Text { get; } = string.Join(Listening.Lines.Spaced(Lines) ? " " : string.Empty, Lines.Select(l => l.Text.Replace("\n", Listening.Lines.Spaced([l]) ? " " : string.Empty, StringComparison.Ordinal).Trim()));

    /// <summary>Divides lines into groups that each end where a sentence does, or where nobody talks for a while.</summary>
    /// <param name="lines">The lines, in order.</param>
    /// <param name="heard">Up to where the sound was listened to.</param>
    public static IReadOnlyList<Sentences> Of(IReadOnlyList<Line> lines, double heard)
    {
        var groups = new List<Sentences>();
        for (var from = 0; from < lines.Count;)
        {
            var next = from + 1;
            var length = Length(lines[from]);
            while (next < lines.Count && !Ends(lines[next - 1]) && lines[next].Start < lines[next - 1].End + 2 && length + Length(lines[next]) < Longest
                && lines[next].End - lines[from].Start < LongestTime)
            {
                length += Length(lines[next++]);
            }

            var last = lines[next - 1];
            var whole = next < lines.Count || Ends(last) || heard > last.End + 2 || length > Longest * 3 / 4 || last.End - lines[from].Start > LongestTime * 3 / 4;
            groups.Add(new Sentences([.. lines.Skip(from).Take(next - from)], next < lines.Count ? lines[next].Start : heard, whole));
            from = next;
        }

        return groups;
    }

    /// <summary>The translation as subtitles, each at about the time when that part was said.</summary>
    public IReadOnlyList<Line> With(string translation)
    {
        var words = Listening.Lines.Split(translation, [(translation, 0)]);
        if (words.Count == 0)
        {
            return Lines;
        }

        double all = words.Sum(w => w.Text.Length + 1), said = Lines.Sum(l => l.Text.Length + 1), before = 0;
        var timed = words.Select(w =>
        {
            var at = before / all * said;
            before += w.Text.Length + 1;
            foreach (var line in Lines)
            {
                var length = line.Text.Length + 1;
                if (at < length)
                {
                    return w with { Time = line.Start + (at / length * (Math.Max(line.Start, Until(line)) - line.Start)) };
                }

                at -= length;
            }

            return w with { Time = Lines[^1].Start };
        }).ToList();
        return Listening.Lines.Make(timed, Lines[^1].End);
    }

    /// <summary>Characters of languages without spaces say about twice as much.</summary>
    private static int Length(Line line) => line.Text.Length * (Listening.Lines.Spaced([line]) ? 1 : 2);

    private static bool Ends(Line line) => Listening.Lines.EndsSentence(line.Text);

    /// <summary>When its last word was said, about. Lines stay a little longer than that.</summary>
    private double Until(Line line)
    {
        var next = Lines.FirstOrDefault(l => l.Start > line.Start);
        return next is null ? line.End : Math.Min(line.End, next.Start);
    }
}
