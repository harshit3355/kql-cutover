using System.Text;
using System.Text.RegularExpressions;

namespace KqlCutover;

/// <summary>
/// Benchmark on the frozen corpus: the tool against two baselines, all checked by the same
/// emulator comparison. Baseline A is Microsoft's documented column table applied as a text
/// replace (the two tables and the five mapped columns); baseline B is the naive sed (drop
/// _CL and every _s/_g/_d suffix). Baselines never refuse, so whatever they get wrong goes
/// out silently. Only counts are written: no third-party query text, and no timings.
/// Usage: kql-cutover bench corpus/manifest.jsonl corpus/raw bench/RESULTS.md
/// </summary>
internal static partial class Bench
{
    static readonly string[] Formats = ["hcl", "bicep", "json", "kql"];
    static readonly string[] DocColumns = ["ContainerAppName_s", "RevisionName_s", "ContainerName_s", "Stream_s", "Log_s"];

    [GeneratedRegex(@"\b([A-Za-z][A-Za-z0-9]*)_[sgd]\b")]
    private static partial Regex Suffix();

    static string BaselineA(string q)
    {
        foreach (var t in Legacy.All) q = q.Replace(t, Schema.NewTableOf[t], StringComparison.Ordinal);
        foreach (var c in DocColumns) q = Regex.Replace(q, $@"\b{c}\b", c[..^2]);
        return q;
    }

    static string BaselineB(string q) => Suffix().Replace(q.Replace("Logs_CL", "Logs", StringComparison.Ordinal), "$1");

    public static int Run(string manifest, string rawDir, string outPath)
    {
        var findings = CorpusScan.Load(manifest, rawDir);
        var inScope = findings.Where(x => Formats.Contains(x.Finding.Format)).ToList();
        var distinct = inScope.GroupBy(x => (x.Finding.Format, Regex.Replace(x.Finding.Query, @"\s+", " ").Trim()))
            .Select(g => g.First()).ToList();
        var kusto = KustoClient.FromEnvironment();
        Prover.CreateTables(kusto);

        var tool = new Dictionary<string, int>();
        var baseA = new Dictionary<string, int>();
        var baseB = new Dictionary<string, int>();
        var refusals = new Dictionary<string, int>();
        var refusedB = new Dictionary<string, int>(); // what the naive sed did where the tool refused
        int n = 0;
        foreach (var (f, aliases) in distinct)
        {
            if (++n % 100 == 0) Console.Error.WriteLine($"  {n}/{distinct.Count}");
            var r = Rewriter.Rewrite(f, aliases);
            string outcome;
            if (!r.Rewritten)
            {
                outcome = "refused";
                // Column names become X, the detail after a colon goes, and alias names (third-party identifiers) too.
                var key = Regex.Replace(r.Refusal!, @"[A-Za-z_]+_[sgdbt]\b|\(\.\w+\)|: .*$|(?<=alias )\w+", m => m.Value.StartsWith(':') ? "" : "X");
                refusals[key] = refusals.GetValueOrDefault(key) + 1;
            }
            else outcome = r.Edits.Count == 0 ? "no change needed" : Prove(kusto, r, Debug);
            Add(tool, outcome);

            // The baselines rewrite whatever parses; refusals for program code and ARM expressions stand for them too.
            bool runnable = f.Refusal == null && f.Via == null && Placeholders.SyntaxError(f) == null;
            Add(baseA, runnable ? Prove(kusto, Baseline(f, BaselineA(f.Query))) : "not attempted");
            var b = runnable ? Prove(kusto, Baseline(f, BaselineB(f.Query))) : "not attempted";
            Add(baseB, b);
            if (outcome == "refused") Add(refusedB, b);
        }

        var md = new StringBuilder();
        md.AppendLine("# Benchmark: frozen corpus, IaC formats");
        md.AppendLine();
        md.AppendLine($"{findings.Count} queries found in the corpus; {inScope.Count} in Terraform, Bicep, ARM/workbook JSON and .kql files; " +
                      $"**{distinct.Count} distinct** (whitespace-normalized) are benchmarked.");
        md.AppendLine();
        md.AppendLine("| outcome | kql-cutover | baseline A: doc's column table as text replace | baseline B: naive sed |");
        md.AppendLine("|---|---|---|---|");
        foreach (var o in new[] { Proof.Proven, Proof.Vacuous, "no change needed", "refused", Proof.NotEquivalent, Proof.RewriteFails,
                                  Proof.OriginalFails, "not attempted", "harness error" })
            md.AppendLine($"| {o} | {tool.GetValueOrDefault(o)} | {baseA.GetValueOrDefault(o)} | {baseB.GetValueOrDefault(o)} |");
        md.AppendLine($"| **wrong** (not equivalent + rewrite fails) | **{Wrong(tool)}** | **{Wrong(baseA)}** | **{Wrong(baseB)}** |");
        md.AppendLine();
        md.AppendLine("Where kql-cutover refused, baseline B (naive sed) got: " +
                      string.Join(", ", refusedB.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")) + ".");
        md.AppendLine();
        md.AppendLine("Refusal reasons (kql-cutover):");
        md.AppendLine();
        foreach (var (k, v) in refusals.OrderByDescending(p => p.Value)) md.AppendLine($"- {v}: {k}");
        File.WriteAllText(outPath, md.ToString());
        Console.WriteLine(md);
        return 0;
    }

    static int harnessErrors;

    // Investigation only: KQLCUTOVER_BENCH_DEBUG=1 dumps the tool's not-equivalent and vacuous cases
    // (third-party query text) into .work/, which is gitignored.
    static readonly bool Debug = Environment.GetEnvironmentVariable("KQLCUTOVER_BENCH_DEBUG") == "1";

    static int Wrong(Dictionary<string, int> d) => d.GetValueOrDefault(Proof.NotEquivalent) + d.GetValueOrDefault(Proof.RewriteFails);

    static void Add(Dictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;

    static RewriteResult Baseline(Finding f, string text) =>
        new(f, text, text == f.Query ? [] : [new Edit(0, f.Query.Length, text)], null, [], []);

    static string Prove(KustoClient k, RewriteResult r, bool debug = false)
    {
        if (r.Edits.Count == 0) return "no change needed";
        // Query failures come back as Proof outcomes; anything thrown is the harness (seeding, transport).
        try
        {
            var p = Prover.Prove(r, k);
            if (debug && p.Outcome is Proof.NotEquivalent or Proof.Vacuous)
                File.AppendAllText(p.Outcome == Proof.Vacuous ? ".work/bench-vacuous.txt" : ".work/bench-not-equivalent.txt", $"== {r.Finding.Path}\n{r.Finding.Query}\n-- rewrite\n{r.NewQuery}\n-- {p.Detail}\n\n");
            return p.Outcome;
        }
        catch (Exception e) when (e is KustoException or HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (harnessErrors++ < 5) Console.Error.WriteLine($"  harness error: {e.Message[..Math.Min(200, e.Message.Length)]}");
            return "harness error";
        }
    }
}
