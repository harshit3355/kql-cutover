using System.Text.Json;
using System.Text.RegularExpressions;

namespace KqlCutover;

/// <summary>
/// Scans the frozen benchmark corpus: corpus/manifest.jsonl lists (repo, path, blob) and the
/// blobs sit in a folder named by SHA. Each repository is scanned on its own, so an alias
/// defined in one repository never matches queries in another.
/// Usage: kql-cutover scan-manifest corpus/manifest.jsonl corpus/raw [out.jsonl]
/// </summary>
internal static class CorpusScan
{
    /// <summary>Every finding in the corpus, scanned repository by repository, with that repository's aliases.</summary>
    public static List<(Finding Finding, IReadOnlyDictionary<string, Finding> Aliases)> Load(string manifest, string rawDir)
    {
        var result = new List<(Finding, IReadOnlyDictionary<string, Finding>)>();
        var entries = File.ReadLines(manifest).Select(l => JsonDocument.Parse(l).RootElement)
            .Select(e => (Repo: e.GetProperty("repo").GetString()!, Path: e.GetProperty("path").GetString()!, Blob: e.GetProperty("blob").GetString()!));
        foreach (var repo in entries.GroupBy(e => e.Repo))
        {
            var texts = repo.Select(e => (e, raw: System.IO.Path.Combine(rawDir, e.Blob))).Where(x => File.Exists(x.raw))
                .Select(x => ($"{x.e.Repo}/{x.e.Path}", File.ReadAllText(x.raw))).ToList();
            var r = Scanner.Scan(texts);
            result.AddRange(r.Findings.Select(f => (f, r.Aliases)));
        }
        return result;
    }

    public static int Run(string manifest, string rawDir, string? outPath)
    {
        var entries = File.ReadLines(manifest)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Select(e => (Repo: e.GetProperty("repo").GetString()!, Path: e.GetProperty("path").GetString()!, Blob: e.GetProperty("blob").GetString()!))
            .ToList();
        var findings = new List<Finding>();
        var rewrites = new List<RewriteResult>();
        int files = 0, missing = 0, aliases = 0;
        foreach (var repo in entries.GroupBy(e => e.Repo))
        {
            var texts = new List<(string Path, string Text)>();
            foreach (var e in repo)
            {
                var raw = System.IO.Path.Combine(rawDir, e.Blob);
                if (!File.Exists(raw)) { missing++; continue; }
                texts.Add(($"{e.Repo}/{e.Path}", File.ReadAllText(raw)));
            }
            files += texts.Count;
            var r = Scanner.Scan(texts);
            findings.AddRange(r.Findings);
            rewrites.AddRange(r.Findings.Select(f => Rewriter.Rewrite(f, r.Aliases)));
            aliases += r.Aliases.Count;
        }

        Console.WriteLine("rewrite outcomes by format (rewritten / refused):");
        foreach (var g in rewrites.GroupBy(x => x.Finding.Format).OrderByDescending(g => g.Count()))
            Console.WriteLine($"    {g.Key,-6} {g.Count(x => x.Rewritten),6} / {g.Count(x => !x.Rewritten),6}");
        Console.WriteLine("  top refusal reasons (all formats):");
        foreach (var g in rewrites.Where(x => !x.Rewritten)
                     .GroupBy(x =>
                     {
                         var k = System.Text.RegularExpressions.Regex.Replace(x.Refusal!, @"\(\.\w+\)|[A-Za-z_]+_[sgdbt]\b|: .*$", "X");
                         return k[..Math.Min(90, k.Length)];
                     })
                     .OrderByDescending(g => g.Count()).Take(14))
            Console.WriteLine($"    {g.Count(),6}  {g.Key}");
        Console.WriteLine($"  warnings: {rewrites.Count(x => x.Warnings.Count > 0)}; renamed output columns: {rewrites.Count(x => x.RenamedOutputs.Count > 0)}");

        var rows = findings.Select(f => new
        {
            f.Path, f.Format, f.Context, f.Line, f.Via, f.Refusal,
            Syntax = f.Refusal == null ? Placeholders.SyntaxError(f) : null,
            Placeholders = Placeholders.Find(f).Count,
            Key = Regex.Replace(f.Query, @"\s+", " ").Trim(),
            f.Query,
        }).ToList();
        int distinct = rows.Select(r => r.Key).Distinct().Count();
        var usable = rows.Where(r => r.Refusal == null && r.Syntax == null).ToList();

        Console.WriteLine($"{files} files scanned ({missing} blobs missing), {rows.Count} queries found ({distinct} distinct texts)");
        Console.WriteLine($"  parse after placeholder stand-ins: {usable.Count} ({usable.Select(r => r.Key).Distinct().Count()} distinct)");
        Console.WriteLine($"  refused: {rows.Count(r => r.Refusal != null)}; syntax errors: {rows.Count(r => r.Refusal == null && r.Syntax != null)}");
        Console.WriteLine($"  reached only through a saved-search alias: {rows.Count(r => r.Via != null)} ({aliases} aliases defined)");
        Console.WriteLine($"  with placeholders: {rows.Count(r => r.Placeholders > 0)}");
        Console.WriteLine("  by format (found / parse):");
        foreach (var g in rows.GroupBy(r => r.Format).OrderByDescending(g => g.Count()))
            Console.WriteLine($"    {g.Key,-6} {g.Count(),6} / {g.Count(r => r.Refusal == null && r.Syntax == null),6}");
        Console.WriteLine("  refusal reasons:");
        foreach (var g in rows.Where(r => r.Refusal != null).GroupBy(r => r.Refusal![..Math.Min(60, r.Refusal!.Length)]).OrderByDescending(g => g.Count()).Take(8))
            Console.WriteLine($"    {g.Count(),6}  {g.Key}");

        if (outPath != null)
        {
            using var w = new StreamWriter(outPath);
            foreach (var r in rows) w.WriteLine(JsonSerializer.Serialize(r));
        }
        return 0;
    }
}
