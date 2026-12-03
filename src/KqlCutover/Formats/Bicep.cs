using System.Text.RegularExpressions;

namespace KqlCutover.Formats;

/// <summary>
/// Bicep. Finds '...' strings (with ${...} interpolation) and ''' multi-line blocks that
/// depend on a legacy table, with their property path. A saved search that sets
/// functionAlias over a legacy query registers that alias.
/// </summary>
internal static partial class Bicep
{
    [GeneratedRegex(@"([A-Za-z_]\w*)\s*:\s*$")]
    private static partial Regex PropertyBefore();

    [GeneratedRegex(@"^\s*resource\s+(\w+)\s+'([^'@]+)")]
    private static partial Regex ResourceHeader();

    sealed class Block(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, string> Strings { get; } = new(StringComparer.Ordinal);
        public List<Finding> Findings { get; } = [];
    }

    public static void Scan(ScanContext cx)
    {
        var t = cx.Text;
        var blocks = new List<Block>();
        int stmt = 0, nesting = 0, i = 0;
        while (i < t.Length)
        {
            int skipped = Scanning.SkipComment(t, i, hash: false);
            if (skipped != i) { i = skipped; continue; }
            char c = t[i];
            if (c == '\'')
            {
                var prop = PropertyBefore().Match(t[stmt..i]) is { Success: true } m ? m.Groups[1].Value : null;
                bool multi = string.CompareOrdinal(t, i, "'''", 0, 3) == 0;
                int start = multi ? i + 3 : i + 1;
                int end = multi ? t.IndexOf("'''", start, StringComparison.Ordinal) : Scanning.StringEnd(t, i, '\'') - 1;
                if (end < 0) end = t.Length;
                // functionAlias names the alias; it is not a caller of it.
                var f = prop == "functionAlias" ? null
                    : cx.Add(t, start, end - start, multi ? Encoding.Raw : Encoding.BicepString, Context(blocks, prop));
                if (prop != null && blocks.Count > 0)
                {
                    blocks[^1].Strings[prop] = Codec.Decode(multi ? Encoding.Raw : Encoding.BicepString, t[start..end]).Text;
                    if (f != null) blocks[^1].Findings.Add(f);
                }
                i = multi ? Math.Min(t.Length, end + 3) : end + 1;
                continue;
            }
            switch (c)
            {
                case '{':
                    blocks.Add(new Block(BlockName(t[stmt..i])));
                    stmt = i + 1;
                    break;
                case '}':
                    if (blocks.Count > 0)
                    {
                        var b = blocks[^1];
                        if (b.Strings.TryGetValue("functionAlias", out var alias) && alias.Length > 0
                            && b.Findings.FirstOrDefault(f => f.Via == null) is { } def)
                            cx.Aliases[alias] = def;
                        blocks.RemoveAt(blocks.Count - 1);
                    }
                    stmt = i + 1;
                    break;
                case '(' or '[': nesting++; break;
                case ')' or ']': nesting = Math.Max(0, nesting - 1); break;
                case '\n' when nesting == 0: stmt = i + 1; break;
            }
            i++;
        }
    }

    static string BlockName(string header)
    {
        header = header.Trim().TrimEnd('[', '(').TrimEnd(); // an object inside an array: name the array
        if (ResourceHeader().Match(header) is { Success: true } r)
            return $"resource {r.Groups[1].Value} '{r.Groups[2].Value}'";
        var prop = Regex.Match(header, @"([A-Za-z_]\w*)\s*:\s*$");
        if (prop.Success) return prop.Groups[1].Value;
        var lastLine = header.Split('\n')[^1].Trim();
        return lastLine.Length > 60 ? lastLine[..60] : lastLine;
    }

    static string Context(List<Block> blocks, string? prop)
    {
        var parts = blocks.Select(b => b.Name).Where(n => n.Length > 0).ToList();
        if (prop != null) parts.Add(prop);
        return string.Join(" > ", parts);
    }
}
