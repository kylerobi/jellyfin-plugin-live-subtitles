namespace Jellyfin.Plugin.LiveSubtitles.Listening;

/// <summary>What was heard in one video or channel, and in which parts of it. More than one viewer can add to it at the same time.</summary>
public sealed class Transcript
{
    private readonly Lock _lock = new();
    private readonly List<Line> _lines = [];
    private readonly List<Part> _parts = [];
    private bool _changed;

    public Transcript()
    {
    }

    public Transcript(IEnumerable<Line> lines, IEnumerable<(double From, double To)> parts, double? finish, string? language)
    {
        _lines.AddRange(lines);
        _parts.AddRange(parts.Select(p => new Part { From = p.From, To = p.To }));
        Finish = finish ?? double.MaxValue;
        Language = language;
    }

    /// <summary>A part that was listened to in one go.</summary>
    public sealed class Part
    {
        public double From { get; init; }

        public double To { get; internal set; }
    }

    /// <summary>Gets or sets under which name it's kept, or null when it isn't.</summary>
    internal string? Key { get; set; }

    /// <summary>Gets or sets a value indicating whether it turned out to say the same as the one it's a translation of, so it needn't be kept.</summary>
    internal bool Same { get; set; }

    /// <summary>Gets what it belongs to.</summary>
    internal object? Of { get; init; }

    /// <summary>Gets or sets the language that was heard, when the file doesn't say.</summary>
    public string? Language { get; set; }

    /// <summary>Gets where the sound turned out to end.</summary>
    public double Finish { get; private set; } = double.MaxValue;

    /// <summary>Gets a value indicating whether all of it was listened to.</summary>
    public bool Complete => Finish < double.MaxValue && HeardFrom(0) == double.MaxValue;

    /// <summary>Starts a part here.</summary>
    public Part Begin(double from)
    {
        lock (_lock)
        {
            _parts.RemoveAll(p => p.To <= p.From);
            var part = new Part { From = from, To = from };
            _parts.Add(part);
            return part;
        }
    }

    /// <summary>Adds what was heard in a part, which now goes up to here.</summary>
    public void Add(Part part, double to, IEnumerable<Line> lines)
    {
        lock (_lock)
        {
            // Where two parts meet, or two people watch the same, the first one's words stay.
            var before = _lines.Count;
            _lines.AddRange(lines.Where(l => !_parts.Any(p => p != part && p.From <= l.Start && p.To > l.Start)
                && !_lines.Any(o => Math.Abs(o.Start - l.Start) < 0.3 || (o.Text == l.Text && o.Start < l.End && l.Start < o.End))).ToList());
            _changed |= _lines.Count > before || to > part.To;
            part.To = Math.Max(part.To, to);
            if (!_parts.Contains(part))
            {
                _parts.Add(part); // it was still empty when another one began
            }
        }
    }

    public void End(double at)
    {
        lock (_lock)
        {
            _changed |= Finish != at;
            Finish = at;
        }
    }

    /// <summary>The first time from here on that hasn't been listened to.</summary>
    public double After(double at)
    {
        lock (_lock)
        {
            for (var i = 0; i <= _parts.Count; i++)
            {
                var found = _parts.Where(p => p.From - 0.5 <= at && p.To > at).Select(p => (double?)p.To).Max();
                if (found is null)
                {
                    break;
                }

                at = found.Value;
            }
        }

        return at;
    }

    /// <summary>The last stretch before this time that nobody listened to.</summary>
    public (double From, double To) LastGap(double end)
    {
        var parts = Everything().Parts;
        for (var i = parts.Count - 1; i >= 0; i--)
        {
            if (parts[i].To < end - 0.5)
            {
                return (parts[i].To, end);
            }

            end = Math.Min(end, parts[i].From);
        }

        return (0, end);
    }

    /// <summary>The same, but without an end when everything up to the end was listened to.</summary>
    public double HeardFrom(double at)
    {
        var to = After(at);
        return to >= Finish - 0.5 ? double.MaxValue : to;
    }

    /// <summary>How many seconds have been listened to.</summary>
    public double Length() => Everything().Parts.Sum(p => p.To - p.From);

    /// <summary>The lines after the first so many, in the order they were made.</summary>
    public IReadOnlyList<Line> Skip(int count)
    {
        lock (_lock)
        {
            return _lines.Skip(count).ToList();
        }
    }

    /// <summary>The subtitles that show between two times, in the order they were made.</summary>
    public IReadOnlyList<Line> Between(double from, double to)
    {
        lock (_lock)
        {
            return _lines.Where(l => l.Start < to && l.End > from).ToList();
        }
    }

    /// <summary>What is said at a time: the one that started last.</summary>
    public string? LineAt(double at)
    {
        lock (_lock)
        {
            return _lines.Where(l => l.Start <= at && l.End > at).MaxBy(l => l.Start)?.Text;
        }
    }

    /// <summary>Everything in the order of the video, with parts that touch as one.</summary>
    internal (IReadOnlyList<Line> Lines, IReadOnlyList<(double From, double To)> Parts) Everything()
    {
        lock (_lock)
        {
            var parts = new List<(double From, double To)>();
            foreach (var part in _parts.Where(p => p.To > p.From).OrderBy(p => p.From))
            {
                if (parts.Count > 0 && part.From <= parts[^1].To + 0.01)
                {
                    parts[^1] = (parts[^1].From, Math.Max(parts[^1].To, part.To));
                }
                else
                {
                    parts.Add((part.From, part.To));
                }
            }

            return (_lines.OrderBy(l => l.Start).ToList(), parts);
        }
    }

    /// <summary>Whether something was added since the last time this was asked.</summary>
    internal bool TakeChanged()
    {
        lock (_lock)
        {
            var changed = _changed;
            _changed = false;
            return changed;
        }
    }
}
