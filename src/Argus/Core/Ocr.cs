using System.Drawing.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Argus.Core;

public sealed record OcrLine(string Text, Rectangle Box, List<(string text, Rectangle box)> Words);

/// <summary>
/// On-device OCR (Windows.Media.Ocr). The fallback sense for surfaces with no accessibility tree:
/// games, canvases, remote desktops, images, video.
/// </summary>
public static class Ocr
{
    private static readonly Dictionary<string, OcrEngine?> Engines = [];

    public static string[] Languages() => OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToArray();

    private static OcrEngine? TryEngine(string? lang)
    {
        lock (Engines)
        {
            var key = lang ?? "";
            if (!Engines.TryGetValue(key, out var engine))
            {
                try
                {
                    engine = lang == null
                        ? OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(e => e != null)
                        : OcrEngine.TryCreateFromLanguage(new Language(lang));
                }
                catch { engine = null; }
                Engines[key] = engine;
            }
            return engine;
        }
    }

    private static OcrEngine Engine(string? lang) => TryEngine(lang) ?? throw new ToolError(lang == null
        ? "No OCR language pack is installed on this machine (Settings → Time & language → Language → add a language with OCR)."
        : $"OCR language '{lang}' is not installed. Available: {string.Join(", ", Languages())}.");

    /// <summary>
    /// Recognise text in a bitmap. Boxes are returned in screen pixels given the bitmap's screen origin.
    /// On a machine whose primary OCR language is not English, a second English pass runs too and the better
    /// reading wins line by line: a Cyrillic engine reads "ALPHA" as "АИРНА", an English one reads "Привет" as "npnBeT".
    /// </summary>
    public static List<OcrLine> Recognize(Bitmap source, Point screenOrigin, string? lang = null)
    {
        var primary = Engine(lang);
        OcrEngine? english = null;
        if (lang == null && !primary.RecognizerLanguage.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            var tag = OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).FirstOrDefault(t => t.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            if (tag != null) english = TryEngine(tag);
        }

        // Small UI text recognises far better upscaled; cap by the engine's maximum dimension.
        double scale = source.Height < 1400 && source.Width < 2600 ? 2.0 : 1.0;
        int max = (int)OcrEngine.MaxImageDimension;
        scale = Math.Min(scale, Math.Min(max / (double)source.Width, max / (double)source.Height));
        Bitmap work = Math.Abs(scale - 1.0) > 0.01 ? ScreenCap.Resize(source, (int)(source.Width * scale), (int)(source.Height * scale)) : source;
        try
        {
            using var ms = new MemoryStream();
            work.Save(ms, ImageFormat.Bmp);
            ms.Position = 0;
            var (first, second) = Task.Run(async () =>
            {
                using var ras = ms.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(ras);
                using var sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                var a = await primary.RecognizeAsync(sb);
                var b = english != null ? await english.RecognizeAsync(sb) : null;
                return (a, b);
            }).GetAwaiter().GetResult();

            var lines = Convert(first, scale, screenOrigin);
            if (second == null) return lines;
            var en = Convert(second, scale, screenOrigin);
            var merged = new List<OcrLine>(lines.Count);
            var used = new HashSet<OcrLine>();
            foreach (var line in lines)
            {
                var twin = en.FirstOrDefault(e => !used.Contains(e) && SameLine(e.Box, line.Box));
                if (twin != null && LooksEnglish(twin)) { merged.Add(twin); used.Add(twin); }
                else { merged.Add(line); if (twin != null) used.Add(twin); }
            }
            // Text only the English pass saw.
            foreach (var e in en)
                if (!used.Contains(e) && LooksEnglish(e) && !lines.Any(l => SameLine(e.Box, l.Box))) merged.Add(e);
            merged.Sort((a, b) => Math.Abs(a.Box.Y - b.Box.Y) > Math.Min(a.Box.Height, b.Box.Height) / 2 ? a.Box.Y.CompareTo(b.Box.Y) : a.Box.X.CompareTo(b.Box.X));
            return merged;
        }
        finally { if (!ReferenceEquals(work, source)) work.Dispose(); }
    }

    private static List<OcrLine> Convert(OcrResult result, double scale, Point origin)
    {
        var lines = new List<OcrLine>();
        foreach (var line in result.Lines)
        {
            var words = new List<(string, Rectangle)>();
            Rectangle box = Rectangle.Empty;
            foreach (var w in line.Words)
            {
                var r = new Rectangle(
                    origin.X + (int)(w.BoundingRect.X / scale), origin.Y + (int)(w.BoundingRect.Y / scale),
                    (int)Math.Ceiling(w.BoundingRect.Width / scale), (int)Math.Ceiling(w.BoundingRect.Height / scale));
                words.Add((w.Text, r));
                box = box.IsEmpty ? r : Rectangle.Union(box, r);
            }
            if (words.Count > 0) lines.Add(new OcrLine(line.Text, box, words));
        }
        return lines;
    }

    private static bool SameLine(Rectangle a, Rectangle b)
    {
        int vy = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        int vx = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        return vy > Math.Min(a.Height, b.Height) / 2 && vx > Math.Min(a.Width, b.Width) / 2;
    }

    /// <summary>
    /// Is this English-engine reading believable as Latin text? Real Latin words come out with consistent casing
    /// ("Save", "ALPHA", "file"); Cyrillic forced through an English engine comes out as case salad ("npnBeT", "COXPAHhTb").
    /// </summary>
    private static bool LooksEnglish(OcrLine line)
    {
        int words = 0, clean = 0;
        foreach (var (text, _) in line.Words)
        {
            var letters = text.Where(char.IsLetter).ToArray();
            if (letters.Length < 3) continue;
            words++;
            if (letters.Any(c => c > 0x24F)) continue; // non-Latin script slipped through
            bool allLower = letters.All(char.IsLower), allUpper = letters.All(char.IsUpper);
            bool capitalised = char.IsUpper(letters[0]) && letters.Skip(1).All(char.IsLower);
            bool camel = !allLower && !allUpper && !capitalised && letters.Skip(1).Count(char.IsUpper) <= 1 && char.IsLower(letters[^1]) && letters.Length >= 6;
            if (allLower || allUpper || capitalised || camel) clean++;
        }
        if (words == 0)
        {
            // Only short tokens (numbers, "OK", "x"): believable when it is plain ASCII.
            return line.Text.All(c => c < 0x80);
        }
        return clean * 10 >= words * 8;
    }

    /// <summary>Find a phrase in OCR output; returns the bounding box of each occurrence (word-accurate).</summary>
    public static List<(string text, Rectangle box)> Find(List<OcrLine> lines, string query)
    {
        var hits = new List<(string, Rectangle)>();
        var q = Normalize(query);
        if (q.Length == 0) return hits;
        foreach (var line in lines)
        {
            // Slide over word windows so a multi-word query maps to an exact box, not the whole line.
            for (int i = 0; i < line.Words.Count; i++)
            {
                string acc = "";
                Rectangle box = Rectangle.Empty;
                for (int j = i; j < line.Words.Count && j < i + 12; j++)
                {
                    acc += Normalize(line.Words[j].text);
                    box = box.IsEmpty ? line.Words[j].box : Rectangle.Union(box, line.Words[j].box);
                    if (acc.Length >= q.Length)
                    {
                        if (acc.Contains(q, StringComparison.Ordinal)) { hits.Add((string.Join(" ", line.Words.Skip(i).Take(j - i + 1).Select(w => w.text)), box)); i = j; }
                        break;
                    }
                }
            }
        }
        return hits;
    }

    private static string Normalize(string s)
    {
        Span<char> buf = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        int n = 0;
        foreach (var ch in s) if (char.IsLetterOrDigit(ch)) buf[n++] = char.ToLowerInvariant(ch);
        return new string(buf[..n]);
    }
}
