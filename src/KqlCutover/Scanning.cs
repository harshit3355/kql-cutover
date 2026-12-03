using System.Text.RegularExpressions;

namespace KqlCutover;

/// <summary>Decides whether text depends on a legacy table: names one, or calls an alias defined over one.</summary>
public sealed class Matcher
{
    readonly Regex? aliases;

    public Matcher(IEnumerable<string>? aliasNames = null)
    {
        var names = aliasNames?.Distinct().ToArray() ?? [];
        if (names.Length > 0)
            aliases = new Regex(@"(?<![\w.])(" + string.Join("|", names.Select(Regex.Escape)) + @")\b(?!_CL)");
    }

    public bool Wants(string text) => Legacy.Mentions(text) || (aliases?.IsMatch(text) ?? false);

    /// <summary>The alias that made the text interesting, when it names no legacy table itself.</summary>
    public string? Via(string text) =>
        Legacy.Mentions(text) ? null : aliases?.Match(text) is { Success: true } m ? m.Value : null;
}

/// <summary>State shared by the format scanners while they walk one file.</summary>
internal sealed class ScanContext(string path, string format, string text, Matcher matcher)
{
    public string Path { get; } = path;
    public string Format { get; } = format;
    public string Text { get; } = text;
    public Matcher Matcher { get; } = matcher;
    public List<Finding> Findings { get; } = [];

    /// <summary>Function aliases defined over a legacy table (saved searches): alias → its defining query.</summary>
    public Dictionary<string, Finding> Aliases { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Records the span [start, start+length) of the innermost layer's parent text as a
    /// query if it depends on a legacy table. Outer layers come first in <paramref name="outer"/>.
    /// </summary>
    public Finding? Add(string parent, int start, int length, Encoding encoding, string context,
                        IReadOnlyList<Layer>? outer = null, int indent = 0, string? refusal = null)
    {
        var decoded = Codec.Decode(encoding, parent.Substring(start, length), indent).Text;
        if (!Matcher.Wants(decoded)) return null;
        var layers = new List<Layer>(outer ?? []) { new(start, length, encoding, indent) };
        var (line, col) = Scanning.LineCol(Text, layers[0].Start);
        var f = new Finding(Path, Format, context, line, col, layers, decoded, refusal, Matcher.Via(decoded));
        Findings.Add(f);
        return f;
    }
}

internal static class Scanning
{
    /// <summary>Index just past the '}' that closes a template interpolation whose body starts at i.</summary>
    public static int InterpolationEnd(string s, int i, char quote)
    {
        int depth = 1;
        while (i < s.Length && depth > 0)
        {
            char c = s[i];
            if (c == quote) { i = StringEnd(s, i, quote); continue; }
            if (c == '{') depth++;
            else if (c == '}') depth--;
            i++;
        }
        return i;
    }

    /// <summary>
    /// Index just past the closing quote of the quoted string starting at s[i] (a quote).
    /// Handles backslash escapes and nested ${...} interpolation. An unterminated string
    /// ends at the end of its line.
    /// </summary>
    public static int StringEnd(string s, int i, char quote)
    {
        int j = i + 1;
        while (j < s.Length)
        {
            char c = s[j];
            if (c == '\\') { j += 2; continue; }
            if (c == quote) return j + 1;
            if (c == '\n') return j;
            if ((c == '$' || c == '%') && j + 1 < s.Length && s[j + 1] == '{' && s[j - 1] != c && s[j - 1] != '\\')
            {
                j = InterpolationEnd(s, j + 2, quote);
                continue;
            }
            j++;
        }
        return j;
    }

    public static (int Line, int Column) LineCol(string text, int offset)
    {
        int line = 1, lineStart = 0;
        for (int i = 0; i < offset && i < text.Length; i++)
            if (text[i] == '\n') { line++; lineStart = i + 1; }
        return (line, offset - lineStart + 1);
    }

    /// <summary>Skips a // or # line comment or a /* */ block comment at i; returns i unchanged if none.</summary>
    public static int SkipComment(string t, int i, bool hash)
    {
        if (hash && t[i] == '#' || t[i] == '/' && i + 1 < t.Length && t[i + 1] == '/')
        {
            int eol = t.IndexOf('\n', i);
            return eol < 0 ? t.Length : eol;
        }
        if (t[i] == '/' && i + 1 < t.Length && t[i + 1] == '*')
        {
            int end = t.IndexOf("*/", i + 2, StringComparison.Ordinal);
            return end < 0 ? t.Length : end + 2;
        }
        return i;
    }
}
