using System.Text.RegularExpressions;

namespace KqlCutover.Formats;

/// <summary>
/// YAML (Sentinel rules, pipeline variables, Helm values): block scalars (| and >),
/// double- and single-quoted scalars and plain scalars that depend on a legacy table,
/// with their key path. Line based: flow collections and multi-line quoted scalars
/// are not followed.
/// </summary>
internal static partial class Yaml
{
    [GeneratedRegex(@"^(?<ind>[ ]*)(?:-[ ]+)*(?<key>[^\s#:'""][^#:]*?|""[^""]*""|'[^']*')[ ]*:(?:[ ]+(?<val>.*?))?[ \t]*\r?$")]
    private static partial Regex KeyLine();

    [GeneratedRegex(@"^[|>][+-]?\d*[ ]*(#.*)?$")]
    private static partial Regex BlockIndicator();

    public static void Scan(ScanContext cx)
    {
        var t = cx.Text;
        var lines = new List<(int Start, int End)>();
        for (int s = 0; s <= t.Length;)
        {
            int e = t.IndexOf('\n', s);
            if (e < 0) e = t.Length;
            lines.Add((s, e));
            s = e + 1;
        }
        var path = new List<(int Indent, string Key)>();
        for (int li = 0; li < lines.Count; li++)
        {
            var (start, end) = lines[li];
            var line = t[start..end];
            var m = KeyLine().Match(line);
            if (!m.Success) continue;
            int indent = m.Groups["ind"].Length + (line.Length - line.TrimStart(' ', '-').Length - m.Groups["ind"].Length);
            while (path.Count > 0 && path[^1].Indent >= indent) path.RemoveAt(path.Count - 1);
            var key = m.Groups["key"].Value.Trim().Trim('"', '\'');
            path.Add((indent, key));
            var context = string.Join(".", path.Select(p => p.Key));
            var val = m.Groups["val"];
            if (!val.Success || val.Length == 0) continue;
            int valStart = start + val.Index;
            if (BlockIndicator().IsMatch(val.Value))
            {
                // Block content: following lines indented deeper than the key (blank lines included).
                int first = li + 1, last = li, blockIndent = -1;
                for (int k = li + 1; k < lines.Count; k++)
                {
                    var l = t[lines[k].Start..lines[k].End].TrimEnd('\r');
                    if (l.Trim().Length == 0) continue;
                    int ind = l.Length - l.TrimStart(' ').Length;
                    if (ind <= indent) break;
                    if (blockIndent < 0) blockIndent = ind;
                    last = k;
                }
                if (last >= first)
                {
                    int bs = lines[first].Start, be = lines[last].End;
                    if (be > bs && t[be - 1] == '\r') be--;
                    cx.Add(t, bs, be - bs, Encoding.YamlBlock, context, indent: blockIndent);
                    li = last;
                }
                continue;
            }
            switch (val.Value[0])
            {
                case '"':
                    {
                        int close = Scanning.StringEnd(t, valStart, '"');
                        cx.Add(t, valStart + 1, Math.Max(0, close - valStart - 2), Encoding.YamlDouble, context);
                        break;
                    }
                case '\'':
                    {
                        int j = valStart + 1;
                        while (j < end && !(t[j] == '\'' && (j + 1 >= end || t[j + 1] != '\''))) j += t[j] == '\'' ? 2 : 1;
                        cx.Add(t, valStart + 1, j - valStart - 1, Encoding.YamlSingle, context);
                        break;
                    }
                default:
                    {
                        var plain = val.Value;
                        int hash = plain.IndexOf(" #", StringComparison.Ordinal);
                        if (hash >= 0) plain = plain[..hash].TrimEnd();
                        cx.Add(t, valStart, plain.Length, Encoding.Raw, context);
                        break;
                    }
            }
        }
    }
}
