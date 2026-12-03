using KqlCutover.Formats;

namespace KqlCutover;

/// <summary>Finds every query that depends on a legacy table, across a set of files.</summary>
public static class Scanner
{
    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "bin", "obj", ".terraform", ".venv", "venv", "__pycache__" };

    public static string FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".tf" or ".tfvars" or ".hcl" => "hcl",
        ".bicep" or ".bicepparam" => "bicep",
        ".json" or ".jsonc" or ".workbook" => "json",
        ".kql" or ".csl" or ".kusto" => "kql",
        ".yaml" or ".yml" => "yaml",
        ".md" or ".mdx" or ".markdown" => "md",
        _ => "code",
    };

    /// <summary>Files under the given paths (directories recursively, skipping build and VCS folders).</summary>
    public static IEnumerable<string> Expand(IEnumerable<string> inputs)
    {
        foreach (var input in inputs)
        {
            if (File.Exists(input)) { yield return input; continue; }
            if (!Directory.Exists(input)) continue;
            var stack = new Stack<string>([input]);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                foreach (var f in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal)) yield return f;
                foreach (var d in Directory.EnumerateDirectories(dir).OrderDescending(StringComparer.Ordinal))
                    if (!SkipDirs.Contains(Path.GetFileName(d))) stack.Push(d);
            }
        }
    }

    public sealed record Result(IReadOnlyList<Finding> Findings, IReadOnlyDictionary<string, Finding> Aliases);

    /// <summary>
    /// Scans the files. Saved searches that define a function alias over a legacy table
    /// make callers of that alias dependencies too; scanning repeats until no new alias appears.
    /// </summary>
    public static Result Scan(IReadOnlyList<(string Path, string Text)> files)
    {
        var aliases = new Dictionary<string, Finding>(StringComparer.Ordinal);
        List<Finding> findings = [];
        for (int round = 0; round < 5; round++)
        {
            var matcher = new Matcher(aliases.Keys);
            int known = aliases.Count;
            findings = [];
            foreach (var (path, text) in files)
            {
                var cx = ScanText(path, text, matcher);
                findings.AddRange(cx.Findings);
                foreach (var (alias, def) in cx.Aliases) aliases.TryAdd(alias, def);
            }
            if (aliases.Count == known) break;
        }
        return new Result(findings, aliases);
    }

    internal static ScanContext ScanText(string path, string text, Matcher matcher)
    {
        var format = FormatOf(path);
        var cx = new ScanContext(path, format, text, matcher);
        if (!matcher.Wants(text)) return cx;
        switch (format)
        {
            case "hcl": Hcl.Scan(cx); break;
            case "bicep": Bicep.Scan(cx); break;
            case "json": Json.Scan(cx); break;
            case "kql": TextFormats.ScanKql(cx); break;
            case "yaml": Yaml.Scan(cx); break;
            case "md": TextFormats.ScanMarkdown(cx); break;
            default: TextFormats.ScanCodeStrings(cx, $"program code ({Path.GetExtension(path)})"); break;
        }
        if (format is "md" or "yaml") RefineEmbedded(cx);
        return cx;
    }

    /// <summary>
    /// A Markdown fence or YAML block that isn't KQL itself but holds the query in a string
    /// (a CI step's `run: |` script, a bash fence with `az monitor log-analytics query "..."`)
    /// is reported as that string, refused: it lives inside a shell command.
    /// </summary>
    static void RefineEmbedded(ScanContext cx)
    {
        for (int i = cx.Findings.Count - 1; i >= 0; i--)
        {
            var f = cx.Findings[i];
            if (f.Refusal != null || Placeholders.SyntaxError(f) == null) continue;
            var inner = new ScanContext(f.Path, f.Format, f.Query, cx.Matcher);
            TextFormats.ScanCodeStrings(inner, "a shell command or code block");
            if (inner.Findings.Count == 0) continue;
            cx.Findings.RemoveAt(i);
            cx.Findings.InsertRange(i, inner.Findings.Select(s => s with
            {
                Context = f.Context + " > string literal",
                Line = f.Line + s.Line - 1,
                Layers = [.. f.Layers, .. s.Layers],
            }));
        }
    }
}
