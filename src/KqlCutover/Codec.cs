using System.Globalization;
using System.Text;

namespace KqlCutover;

/// <summary>
/// Decoded text plus, for every decoded character, the offset of the raw text
/// it came from (Map.Length == Text.Length + 1; the last entry is the raw
/// length). Rewrites edit raw bytes only where the decoded text changed, so the
/// author's escapes and layout survive everywhere else.
/// </summary>
public sealed record Decoded(string Text, int[] Map)
{
    /// <summary>Maps a decoded span to the raw span it was decoded from.</summary>
    public (int Start, int Length) RawSpan(int start, int length) => (Map[start], Map[start + length] - Map[start]);
}

public static class Codec
{
    public static Decoded Decode(Encoding encoding, string raw, int indent = 0) => encoding switch
    {
        Encoding.HclString => Backslash(raw, Dialect.Hcl),
        Encoding.BicepString => Backslash(raw, Dialect.Bicep),
        Encoding.JsonString or Encoding.YamlDouble or Encoding.CodeString => Backslash(raw, Dialect.Json),
        Encoding.YamlSingle => YamlSingle(raw),
        Encoding.YamlBlock => Dedent(raw, indent),
        _ => Identity(raw),
    };

    /// <summary>Encodes replacement text for insertion into raw text of this encoding.</summary>
    public static string Encode(Encoding encoding, string text) => encoding switch
    {
        Encoding.HclString => Escape(text, '"').Replace("${", "$${").Replace("%{", "%%{"),
        Encoding.BicepString => Escape(text, '\'').Replace("${", "\\${"),
        Encoding.JsonString or Encoding.YamlDouble => Escape(text, '"'),
        Encoding.YamlSingle => text.Replace("'", "''"),
        Encoding.CodeString => throw new InvalidOperationException("program code is never rewritten"),
        _ => text,
    };

    static string Escape(string text, char quote)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == '\\' || c == quote) sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    static Decoded Identity(string raw) => new(raw, Enumerable.Range(0, raw.Length + 1).ToArray());

    enum Dialect { Json, Hcl, Bicep }

    static Decoded Backslash(string raw, Dialect dialect)
    {
        var text = new StringBuilder(raw.Length);
        var map = new List<int>(raw.Length + 1);
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];
            // Template interpolation stays verbatim: it is a placeholder, and its
            // contents follow the host language's expression rules, not string escapes.
            if (dialect != Dialect.Json && (c == '$' || (c == '%' && dialect == Dialect.Hcl)) && At(raw, i + 1, '{')
                && !EscapedTemplate(raw, i, dialect))
            {
                int end = Scanning.InterpolationEnd(raw, i + 2, dialect == Dialect.Hcl ? '"' : '\'');
                for (; i < end; i++) { text.Append(raw[i]); map.Add(i); }
                continue;
            }
            if (c != '\\' || i + 1 >= raw.Length)
            {
                text.Append(c); map.Add(i); i++;
                continue;
            }
            char n = raw[i + 1];
            switch (n)
            {
                case 'n': Add('\n', 2); break;
                case 'r': Add('\r', 2); break;
                case 't': Add('\t', 2); break;
                case 'b' when dialect == Dialect.Json: Add('\b', 2); break;
                case 'f' when dialect == Dialect.Json: Add('\f', 2); break;
                case 'u' when dialect == Dialect.Bicep && At(raw, i + 2, '{'):
                    {
                        int close = raw.IndexOf('}', i + 3);
                        var cp = int.Parse(raw.AsSpan(i + 3, close - i - 3), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        AddString(char.ConvertFromUtf32(cp), close + 1 - i);
                        break;
                    }
                case 'u' when i + 6 <= raw.Length:
                    AddString(((char)int.Parse(raw.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString(), 6);
                    break;
                case 'U' when dialect == Dialect.Hcl && i + 10 <= raw.Length:
                    AddString(char.ConvertFromUtf32(int.Parse(raw.AsSpan(i + 2, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture)), 10);
                    break;
                case '$' when dialect == Dialect.Bicep && At(raw, i + 2, '{'):
                    // \${ is Bicep's literal "${": keep it verbatim so it never reads as a placeholder.
                    text.Append("\\$"); map.Add(i); map.Add(i + 1); i += 2;
                    break;
                default: Add(n, 2); break; // \" \\ \' \/ \$ and anything else: the character itself
            }
        }
        map.Add(raw.Length);
        return new Decoded(text.ToString(), map.ToArray());

        void Add(char ch, int consumed) { text.Append(ch); map.Add(i); i += consumed; }
        void AddString(string s, int consumed)
        {
            foreach (var ch in s) { text.Append(ch); map.Add(i); }
            i += consumed;
        }
    }

    /// <summary>HCL writes a literal ${ as $${ (and %{ as %%{); Bicep writes ${ as \${.</summary>
    static bool EscapedTemplate(string raw, int i, Dialect dialect) =>
        i > 0 && raw[i - 1] == (dialect == Dialect.Hcl ? raw[i] : '\\');

    static bool At(string s, int i, char c) => i < s.Length && s[i] == c;

    static Decoded YamlSingle(string raw)
    {
        var text = new StringBuilder(raw.Length);
        var map = new List<int>(raw.Length + 1);
        for (int i = 0; i < raw.Length; i++)
        {
            text.Append(raw[i]);
            map.Add(i);
            if (raw[i] == '\'' && At(raw, i + 1, '\'')) i++;
        }
        map.Add(raw.Length);
        return new Decoded(text.ToString(), map.ToArray());
    }

    /// <summary>A YAML block scalar: drop the block indentation from every line.</summary>
    static Decoded Dedent(string raw, int indent)
    {
        var text = new StringBuilder(raw.Length);
        var map = new List<int>(raw.Length + 1);
        int i = 0;
        while (i <= raw.Length)
        {
            int eol = raw.IndexOf('\n', i);
            if (eol < 0) eol = raw.Length;
            int skip = 0;
            while (skip < indent && i + skip < eol && (raw[i + skip] == ' ' || raw[i + skip] == '\t')) skip++;
            for (int j = i + skip; j < eol; j++)
            {
                if (raw[j] == '\r' && j == eol - 1) continue;
                text.Append(raw[j]);
                map.Add(j);
            }
            if (eol < raw.Length) { text.Append('\n'); map.Add(eol); }
            i = eol + 1;
        }
        map.Add(raw.Length);
        return new Decoded(text.ToString(), map.ToArray());
    }
}
