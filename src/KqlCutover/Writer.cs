using System.Text;
using System.Text.RegularExpressions;

namespace KqlCutover;

/// <summary>
/// Writes rewrites back into the file. Each edit in a query maps through every encoding layer
/// to the raw bytes it replaces, and the replacement is encoded for each layer on the way out;
/// everything else in the file stays byte for byte.
/// </summary>
public static class Writer
{
    public static string Apply(string fileText, IEnumerable<RewriteResult> rewrites)
    {
        var edits = new List<(int Start, int Length, string Text)>();
        foreach (var r in rewrites.Where(r => r.Rewritten))
        {
            edits.AddRange(r.Edits.Select(e => ToFile(fileText, r.Finding.Layers, e)));
            edits.AddRange(Downstream(fileText, r));
        }
        var ordered = edits.Distinct().OrderByDescending(e => e.Start).ToList();
        for (int i = 1; i < ordered.Count; i++)
            if (ordered[i].Start + ordered[i].Length > ordered[i - 1].Start)
                throw new InvalidOperationException($"overlapping edits at offset {ordered[i].Start}");
        var sb = new StringBuilder(fileText);
        foreach (var e in ordered) sb.Remove(e.Start, e.Length).Insert(e.Start, e.Text);
        return sb.ToString();
    }

    static (int Start, int Length, string Text) ToFile(string fileText, IReadOnlyList<Layer> layers, Edit e)
    {
        var decoded = new List<Decoded>();
        var text = fileText;
        foreach (var l in layers)
        {
            var d = Codec.Decode(l.Encoding, text.Substring(l.Start, l.Length), l.Indent);
            decoded.Add(d);
            text = d.Text;
        }
        int start = e.Start, length = e.Length;
        var replacement = e.Text;
        for (int k = layers.Count - 1; k >= 0; k--)
        {
            var (rs, rl) = decoded[k].RawSpan(start, length);
            start = layers[k].Start + rs;
            length = rl;
            replacement = Codec.Encode(layers[k].Encoding, replacement);
        }
        return (start, length, replacement);
    }

    /// <summary>
    /// Alert settings that name an output column the rewrite renamed: dimension names and the
    /// metric and resource-ID columns, in the same Terraform or Bicep resource as the query.
    /// </summary>
    static IEnumerable<(int Start, int Length, string Text)> Downstream(string fileText, RewriteResult r)
    {
        var f = r.Finding;
        if (r.RenamedOutputs.Count == 0 || f.Format is not ("hcl" or "bicep")) yield break;
        int at = f.Layers[0].Start;
        var resource = new Regex(@"^resource\s", RegexOptions.Multiline);
        int start = resource.Matches(fileText).Where(m => m.Index <= at).Select(m => m.Index).DefaultIfEmpty(0).Max();
        var next = resource.Match(fileText, Math.Min(fileText.Length, at + 1));
        int end = next.Success ? next.Index : fileText.Length;
        var region = fileText[start..end];
        foreach (var (old, @new) in r.RenamedOutputs)
        {
            var rx = f.Format == "hcl"
                ? new Regex($@"\b(name|metric_measure_column|resource_id_column)(\s*=\s*)""{Regex.Escape(old)}""")
                : new Regex($@"\b(name|metricMeasureColumn|resourceIdColumn)(\s*:\s*)'{Regex.Escape(old)}'");
            foreach (Match m in rx.Matches(region))
            {
                int valueStart = start + m.Index + m.Groups[1].Length + m.Groups[2].Length + 1;
                yield return (valueStart, old.Length, @new);
            }
        }
    }
}
