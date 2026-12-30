using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Jellyfin.Plugin.LiveSubtitles.Apps;

/// <summary>Draws subtitles on an empty picture the size of the video, as PNG. Uses the drawing library that comes with Jellyfin.</summary>
public sealed class Drawing(int width, int height) : IDisposable
{
    private readonly Dictionary<string, SKTypeface> _fonts = [];
    private readonly float _size = Math.Min(width * 0.032f, height * 0.058f);
    private (string Top, string Bottom)? _last;
    private byte[] _picture = [];

    public byte[] Picture(string top, string bottom)
    {
        if (_last == (top, bottom))
        {
            return _picture;
        }

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul)) ?? throw new InvalidOperationException("Couldn't make a picture.");
        surface.Canvas.Clear(SKColors.Transparent);
        Draw(surface.Canvas, top, true);
        Draw(surface.Canvas, bottom, false);
        using var image = surface.Snapshot();
        using var pixels = image.PeekPixels();
        using var data = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.NoFilters, 3)) ?? throw new InvalidOperationException("Couldn't write a picture.");
        _picture = data.ToArray();
        _last = (top, bottom);
        return _picture;
    }

    public void Dispose()
    {
        foreach (var font in _fonts.Values)
        {
            font.Dispose();
        }
    }

    private void Draw(SKCanvas canvas, string text, bool top)
    {
        var size = top ? _size * 0.8f : _size;
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).SelectMany(l => Wrap(l, size)).ToList();
        var between = size * 1.25f;
        var y = top ? (height * 0.05f) + size : height - (height * 0.06f) - ((lines.Count - 1) * between);
        foreach (var line in lines)
        {
            Draw(canvas, line, y, size);
            y += between;
        }
    }

    /// <summary>Breaks a line that is wider than the picture.</summary>
    private IEnumerable<string> Wrap(string text, float size)
    {
        var line = string.Empty;
        foreach (var word in text.Split(' '))
        {
            var longer = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && Parts(longer).Sum(p => Width(p, size)) > width * 0.86f)
            {
                yield return line;
                longer = word;
            }

            line = longer;
        }

        yield return line;
    }

    private void Draw(SKCanvas canvas, string text, float y, float size)
    {
        var parts = InOrder(text).ToList();
        var x = (width - parts.Sum(p => Width(p, size))) / 2;
        using var edge = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 235), Style = SKPaintStyle.Stroke, StrokeWidth = size * 0.16f, StrokeJoin = SKStrokeJoin.Round };
        using var fill = new SKPaint { IsAntialias = true, Color = SKColors.White };
        foreach (var part in parts)
        {
            using var font = new SKFont(part.Font, size);
            using var shaper = new SKShaper(part.Font);
            canvas.DrawShapedText(shaper, part.Text, x, y, SKTextAlign.Left, font, edge);
            canvas.DrawShapedText(shaper, part.Text, x, y, SKTextAlign.Left, font, fill);
            x += Width(part, size);
        }
    }

    private static float Width((string Text, SKTypeface Font) part, float size)
    {
        using var font = new SKFont(part.Font, size);
        using var shaper = new SKShaper(part.Font);
        return shaper.Shape(part.Text, font).Width;
    }

    /// <summary>The parts of a line from left to right. Arabic and Hebrew go the other way, but numbers and other words in them don't.</summary>
    private IEnumerable<(string Text, SKTypeface Font)> InOrder(string text)
    {
        var first = text.FirstOrDefault(c => IsLeftward(c) || char.IsLetter(c));
        if (!text.Any(IsLeftward))
        {
            return Parts(text);
        }

        // The words that go against the direction of the line, with what is between them.
        var against = IsLeftward(first);
        bool Other(char c) => against ? !IsLeftward(c) && char.IsLetterOrDigit(c) : IsLeftward(c);
        bool Same(char c) => against ? IsLeftward(c) : !IsLeftward(c) && char.IsLetterOrDigit(c);
        var runs = new List<(string Text, bool Leftward)>();
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            if (Other(text[i]))
            {
                var last = i;
                for (; i < text.Length && !Same(text[i]); i++)
                {
                    last = Other(text[i]) ? i : last;
                }

                i = last + 1;
                var run = text[start..i];

                // Numbers in Arabic's own digits are read from left to right too, but the shaper takes them for Arabic words.
                runs.Add((run.All(c => !char.IsAsciiLetterOrDigit(c)) && run.Any(c => c is >= '\u0660' and <= '\u06F9') && !run.Any(IsLeftward) ? string.Concat(run.Reverse()) : run, !against));
            }
            else
            {
                while (i < text.Length && !Other(text[i]))
                {
                    i++;
                }

                runs.Add((text[start..i], against));
            }
        }

        if (against)
        {
            runs.Reverse();
        }

        return runs.SelectMany(r => r.Leftward ? Parts(r.Text).Reverse() : Parts(r.Text));
    }

    /// <summary>Hebrew, Arabic and the like, without the numbers.</summary>
    private static bool IsLeftward(char c) => !char.IsDigit(c) && c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFE');

    /// <summary>Splits text where another font is needed, because no font has every script.</summary>
    private IEnumerable<(string Text, SKTypeface Font)> Parts(string text)
    {
        var from = 0;
        SKTypeface? font = null;
        for (var i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
        {
            var c = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(text, i) : text[i];
            if (font is not null && (font.ContainsGlyph(c) || char.IsWhiteSpace(text[i])))
            {
                continue;
            }

            var next = FontFor(c);
            if (font is not null && next != font)
            {
                yield return (text[from..i], font);
                from = i;
            }

            font = next;
        }

        if (font is not null)
        {
            yield return (text[from..], font);
        }
    }

    private SKTypeface FontFor(int c)
    {
        if (!_fonts.TryGetValue(string.Empty, out var usual))
        {
            usual = _fonts[string.Empty] = SKTypeface.FromFamilyName("Noto Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        }

        if (usual.ContainsGlyph(c))
        {
            return usual;
        }

        var known = _fonts.Values.FirstOrDefault(f => f.ContainsGlyph(c));
        if (known is not null)
        {
            return known;
        }

        var other = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Bold, null, c);
        if (other is null)
        {
            return usual;
        }

        return _fonts.TryAdd(other.FamilyName, other) ? other : _fonts[other.FamilyName];
    }
}
