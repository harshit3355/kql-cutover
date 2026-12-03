using System.Text.RegularExpressions;

namespace KqlCutover.Formats;

/// <summary>.kql files, Markdown, and string literals in program code.</summary>
internal static partial class TextFormats
{
    /// <summary>A .kql / .csl file is one query.</summary>
    public static void ScanKql(ScanContext cx) => cx.Add(cx.Text, 0, cx.Text.Length, Encoding.Raw, "file");

    [GeneratedRegex(@"^[ ]{0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Multiline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"(?<!`)`([^`\n]+)`(?!`)")]
    private static partial Regex InlineCode();

    /// <summary>Markdown: fenced code blocks, then inline code spans outside fences.</summary>
    public static void ScanMarkdown(ScanContext cx)
    {
        var t = cx.Text;
        var fenced = new List<(int Start, int End)>();
        int pos = 0;
        while (Fence().Match(t, pos) is { Success: true } open)
        {
            var marker = open.Groups[1].Value;
            int bodyStart = Math.Min(t.Length, open.Index + open.Length + 1);
            var close = new Regex($@"^[ ]{{0,3}}{Regex.Escape(marker[0].ToString())}{{{marker.Length},}}[ \t]*\r?$", RegexOptions.Multiline).Match(t, bodyStart);
            int bodyEnd = close.Success ? Math.Max(bodyStart, close.Index - 1) : t.Length;
            if (bodyEnd > bodyStart && t[bodyEnd - 1] == '\r') bodyEnd--;
            var info = open.Groups[2].Value.Trim();
            cx.Add(t, bodyStart, bodyEnd - bodyStart, Encoding.Raw, info.Length > 0 ? $"fenced block ({info})" : "fenced block");
            fenced.Add((open.Index, close.Success ? close.Index + close.Length : t.Length));
            pos = close.Success ? close.Index + close.Length : t.Length;
            if (pos >= t.Length) break;
        }
        foreach (Match m in InlineCode().Matches(t))
            if (!fenced.Any(f => m.Index >= f.Start && m.Index < f.End))
                cx.Add(t, m.Groups[1].Index, m.Groups[1].Length, Encoding.Raw, "inline code");
    }

    static readonly Regex[] Literals =
    [
        new(@"""""""(.*?)""""""", RegexOptions.Singleline),
        new(@"'''(.*?)'''", RegexOptions.Singleline),
        new(@"@""\r?\n(.*?)\r?\n""@", RegexOptions.Singleline),
        new(@"@'\r?\n(.*?)\r?\n'@", RegexOptions.Singleline),
        new(@"`([^`]*)`", RegexOptions.Singleline),
        new(@"""((?:[^""\\\n]|\\.)*)"""),
        new(@"'((?:[^'\\\n]|\\.)*)'"),
    ];

    /// <summary>
    /// String literals in program code (scripts, application code). Found so the report is
    /// complete, but refused: the query may be assembled from parts at run time.
    /// </summary>
    public static void ScanCodeStrings(ScanContext cx, string what)
    {
        var t = cx.Text;
        var taken = new List<(int Start, int End)>();
        foreach (var rx in Literals)
        {
            foreach (Match m in rx.Matches(t))
            {
                var g = m.Groups[1];
                if (!Legacy.Mentions(g.Value) && !cx.Matcher.Wants(g.Value)) continue;
                if (taken.Any(s => g.Index < s.End && g.Index + g.Length > s.Start)) continue;
                taken.Add((g.Index, g.Index + g.Length));
                cx.Add(t, g.Index, g.Length, Encoding.CodeString, $"string literal in {what}",
                       refusal: $"embedded in {what}; edit it by hand (it may be assembled at run time)");
            }
        }
    }
}
