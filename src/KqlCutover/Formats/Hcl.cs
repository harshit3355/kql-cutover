using System.Text.RegularExpressions;

namespace KqlCutover.Formats;

/// <summary>
/// Terraform (HCL native syntax). Finds every "..." string and heredoc that depends on a
/// legacy table, with its block path, e.g.
/// resource "azurerm_monitor_scheduled_query_rules_alert_v2" "errors" > criteria > query.
/// A saved search whose query reads a legacy table and that sets function_alias
/// registers that alias, so callers of the alias are found too.
/// </summary>
internal static partial class Hcl
{
    [GeneratedRegex(@"\G<<(-?)([A-Za-z_][\w-]*)[ \t]*\r?\n")]
    private static partial Regex HeredocStart();

    [GeneratedRegex(@"([A-Za-z_][\w-]*)\s*=\s*$")]
    private static partial Regex AttributeBefore();

    [GeneratedRegex(@"^\s*(resource|data)\s+""([^""]+)""\s+""([^""]+)""")]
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
            int skipped = Scanning.SkipComment(t, i, hash: true);
            if (skipped != i) { i = skipped; continue; }
            char c = t[i];
            if (c == '"')
            {
                int end = Scanning.StringEnd(t, i, '"');
                int len = Math.Max(0, end - i - 2);
                var attr = AttributeBefore().Match(t[stmt..i]) is { Success: true } m ? m.Groups[1].Value : null;
                // function_alias names the alias; it is not a caller of it.
                var f = attr == "function_alias" ? null : cx.Add(t, i + 1, len, Encoding.HclString, Context(blocks, attr));
                if (attr != null && blocks.Count > 0)
                {
                    blocks[^1].Strings[attr] = Codec.Decode(Encoding.HclString, t.Substring(i + 1, len)).Text;
                    if (f != null) blocks[^1].Findings.Add(f);
                }
                i = end;
                continue;
            }
            if (c == '<' && HeredocStart().Match(t, i) is { Success: true } h)
            {
                var attr = AttributeBefore().Match(t[stmt..i]) is { Success: true } m ? m.Groups[1].Value : null;
                int body = h.Index + h.Length, close = body, lineEnd;
                string id = h.Groups[2].Value;
                while (true)
                {
                    lineEnd = t.IndexOf('\n', close);
                    if (lineEnd < 0) lineEnd = t.Length;
                    if (t[close..lineEnd].Trim() == id || lineEnd == t.Length) break;
                    close = lineEnd + 1;
                }
                // The body ends before the newline that precedes the closing marker.
                int bodyEnd = close > body ? close - 1 : body;
                if (bodyEnd > body && t[bodyEnd - 1] == '\r') bodyEnd--;
                var f = cx.Add(t, body, bodyEnd - body, Encoding.Raw, Context(blocks, attr));
                if (f != null && blocks.Count > 0) blocks[^1].Findings.Add(f);
                i = lineEnd;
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
                        Close(cx, blocks[^1]);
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

    static void Close(ScanContext cx, Block b)
    {
        if (b.Name.Contains("azurerm_log_analytics_saved_search", StringComparison.Ordinal)
            && b.Strings.TryGetValue("function_alias", out var alias) && alias.Length > 0
            && b.Findings.FirstOrDefault(f => f.Via == null) is { } def)
            cx.Aliases[alias] = def;
    }

    static string BlockName(string header)
    {
        header = header.Trim().TrimEnd('[', '(').TrimEnd(); // an object inside a list or call: name the attribute
        if (ResourceHeader().Match(header) is { Success: true } r)
            return $"{r.Groups[1].Value} \"{r.Groups[2].Value}\" \"{r.Groups[3].Value}\"";
        int eq = header.LastIndexOf('=');
        if (eq >= 0)
        {
            var before = header[..eq].Trim();
            var name = Regex.Match(before, @"[A-Za-z_][\w-]*$");
            return name.Success ? name.Value : before;
        }
        var lastLine = header.Split('\n')[^1].Trim();
        return lastLine.Length > 60 ? lastLine[..60] : lastLine;
    }

    static string Context(List<Block> blocks, string? attr)
    {
        var parts = blocks.Select(b => b.Name).Where(n => n.Length > 0).ToList();
        if (attr != null) parts.Add(attr);
        return string.Join(" > ", parts);
    }
}
