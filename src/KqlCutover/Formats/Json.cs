namespace KqlCutover.Formats;

/// <summary>
/// JSON: ARM templates, workbooks, portal dashboards, saved searches (comments allowed).
/// A string value that is itself JSON (a workbook's serializedData) is walked as a second
/// layer. A string that is an ARM template expression ("[concat(...)]") is reported as
/// refused: the query is assembled at deploy time.
/// </summary>
internal static class Json
{
    sealed class Node
    {
        public char Kind;            // '{' '[' '"' or 'v' for numbers and literals
        public int Start, Length;    // for strings: the raw content between the quotes
        public List<(string Key, Node Value)>? Props;
        public List<Node>? Items;
    }

    public static void Scan(ScanContext cx)
    {
        if (TryParse(cx.Text, out var root))
            Walk(cx, root!, "$", cx.Text, [], null, 0);
        else
            TextFormats.ScanCodeStrings(cx, "unparseable JSON"); // fall back to string literals
    }

    static void Walk(ScanContext cx, Node n, string path, string parent, IReadOnlyList<Layer> outer, string? resourceType, int depth)
    {
        switch (n.Kind)
        {
            case '{':
                var type = n.Props!.FirstOrDefault(p => p.Key == "type" && p.Value.Kind == '"').Value is { } tn
                    ? Codec.Decode(Encoding.JsonString, parent.Substring(tn.Start, tn.Length)).Text
                    : resourceType;
                var before = cx.Findings.Count;
                foreach (var (key, value) in n.Props!)
                    Walk(cx, value, path + "." + key, parent, outer, type, depth);
                // A saved search: functionAlias next to a query that reads a legacy table.
                var alias = n.Props!.FirstOrDefault(p => p.Key == "functionAlias" && p.Value.Kind == '"').Value;
                if (alias != null && cx.Findings.Skip(before).FirstOrDefault(f => f.Via == null && f.Context.EndsWith(".query", StringComparison.Ordinal)) is { } def)
                {
                    var name = Codec.Decode(Encoding.JsonString, parent.Substring(alias.Start, alias.Length)).Text;
                    if (name.Length > 0) cx.Aliases[name] = def;
                }
                break;
            case '[':
                for (int i = 0; i < n.Items!.Count; i++)
                    Walk(cx, n.Items[i], $"{path}[{i}]", parent, outer, resourceType, depth);
                break;
            case '"':
                var decoded = Codec.Decode(Encoding.JsonString, parent.Substring(n.Start, n.Length)).Text;
                if (!cx.Matcher.Wants(decoded) || path.EndsWith(".functionAlias", StringComparison.Ordinal)) return;
                var trimmed = decoded.TrimStart();
                var context = (resourceType != null ? resourceType + ": " : "") + path;
                if (depth < 3 && (trimmed.StartsWith('{') || trimmed.StartsWith('[')) && TryParse(decoded, out var inner))
                {
                    var layers = new List<Layer>(outer) { new(n.Start, n.Length, Encoding.JsonString) };
                    Walk(cx, inner!, path + " => $", decoded, layers, resourceType, depth + 1);
                    return;
                }
                string? refusal = null;
                if (trimmed.StartsWith('[') && !trimmed.StartsWith("[[", StringComparison.Ordinal) && decoded.TrimEnd().EndsWith(']'))
                    refusal = "the query is assembled by an ARM template expression at deploy time; rewrite it by hand";
                cx.Add(parent, n.Start, n.Length, Encoding.JsonString, context, outer, refusal: refusal);
                break;
        }
    }

    static bool TryParse(string s, out Node? node)
    {
        int i = 0;
        try
        {
            node = Value(s, ref i);
            Ws(s, ref i);
            return i == s.Length;
        }
        catch (FormatException)
        {
            node = null;
            return false;
        }
    }

    static Node Value(string s, ref int i)
    {
        Ws(s, ref i);
        if (i >= s.Length) throw new FormatException();
        switch (s[i])
        {
            case '{':
                {
                    var n = new Node { Kind = '{', Props = [] };
                    i++;
                    Ws(s, ref i);
                    if (Peek(s, i) == '}') { i++; return n; }
                    while (true)
                    {
                        Ws(s, ref i);
                        var key = Str(s, ref i);
                        Ws(s, ref i);
                        Expect(s, ref i, ':');
                        n.Props.Add((Codec.Decode(Encoding.JsonString, s.Substring(key.Start, key.Length)).Text, Value(s, ref i)));
                        Ws(s, ref i);
                        if (Peek(s, i) == ',') { i++; Ws(s, ref i); if (Peek(s, i) == '}') { i++; return n; } continue; }
                        Expect(s, ref i, '}');
                        return n;
                    }
                }
            case '[':
                {
                    var n = new Node { Kind = '[', Items = [] };
                    i++;
                    Ws(s, ref i);
                    if (Peek(s, i) == ']') { i++; return n; }
                    while (true)
                    {
                        n.Items.Add(Value(s, ref i));
                        Ws(s, ref i);
                        if (Peek(s, i) == ',') { i++; Ws(s, ref i); if (Peek(s, i) == ']') { i++; return n; } continue; }
                        Expect(s, ref i, ']');
                        return n;
                    }
                }
            case '"':
                return Str(s, ref i);
            default:
                {
                    int start = i;
                    while (i < s.Length && "{}[],: \t\r\n/".IndexOf(s[i]) < 0) i++;
                    if (i == start) throw new FormatException();
                    return new Node { Kind = 'v', Start = start, Length = i - start };
                }
        }
    }

    static Node Str(string s, ref int i)
    {
        if (Peek(s, i) != '"') throw new FormatException();
        int start = i + 1, j = start;
        while (j < s.Length && s[j] != '"')
        {
            if (s[j] == '\\') j++;
            else if (s[j] == '\n') throw new FormatException();
            j++;
        }
        if (j >= s.Length) throw new FormatException();
        i = j + 1;
        return new Node { Kind = '"', Start = start, Length = j - start };
    }

    static void Ws(string s, ref int i)
    {
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            int after = Scanning.SkipComment(s, i, hash: false);
            if (after == i) return;
            i = after;
        }
    }

    static char Peek(string s, int i) => i < s.Length ? s[i] : '\0';

    static void Expect(string s, ref int i, char c)
    {
        if (Peek(s, i) != c) throw new FormatException();
        i++;
    }
}
