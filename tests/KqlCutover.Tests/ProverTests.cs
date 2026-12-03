using KqlCutover;
using Xunit;

/// <summary>
/// Runs against a Kusto emulator when KUSTO_URL is set (CI starts one as a service container).
/// The emulator is only a correctness oracle here: results are compared, never timed.
/// </summary>
public class ProverTests
{
    [Fact]
    public void Every_fixture_rewrite_is_proven_on_the_emulator()
    {
        if (Environment.GetEnvironmentVariable("KUSTO_URL") is null) return; // no emulator: skip
        var dir = Path.Combine(AppContext.BaseDirectory, "testdata");
        var files = Scanner.Expand([dir]).Select(p => (p, File.ReadAllText(p).ReplaceLineEndings("\n"))).ToList();
        var scan = Scanner.Scan(files);
        var kusto = KustoClient.FromEnvironment();
        Prover.CreateTables(kusto);
        var proofs = scan.Findings.Select(f => Rewriter.Rewrite(f, scan.Aliases))
            .Where(r => r.Rewritten && r.Edits.Count > 0)
            .Select(r => (r.Finding, Proof: Prover.Prove(r, kusto))).ToList();
        Assert.NotEmpty(proofs);
        Assert.All(proofs, p => Assert.True(p.Proof.Outcome == Proof.Proven, $"{p.Finding.Path}:{p.Finding.Line} {p.Proof.Outcome}: {p.Proof.Detail}"));
    }

    [Theory]
    // JSON fields read out of the log, together with column predicates (once vacuous: no row met both).
    [InlineData("ContainerAppConsoleLogs_CL | where ContainerAppName_s == 'checkout' | extend j = parse_json(Log_s) " +
                "| where tostring(j.event) == 'http.request' and toint(j.status) >= 500 | summarize n = count() by bin(TimeGenerated, 5m)")]
    [InlineData("ContainerAppSystemLogs_CL | where Reason_s has_any ('BackOff', 'Failed') and Log_s !has 'probe' | count")]
    // now() in the output: both sides run with the same query_now.
    [InlineData("ContainerAppConsoleLogs_CL | summarize by ContainerAppName_s | extend at = now()")]
    // A fallback row declares its own Log_s; it is renamed with the table's column.
    [InlineData("union isfuzzy=true (ContainerAppConsoleLogs_CL | where Log_s has 'nothing-matches' | project TimeGenerated, Log_s), " +
                "(print TimeGenerated = datetime(2000-01-01), Log_s = 'fallback') | summarize arg_max(TimeGenerated, Log_s)")]
    // The table name in the output changes by design and is mapped before comparing.
    [InlineData("union withsource=Source ContainerAppConsoleLogs_CL | summarize count() by Source")]
    public void Proven_not_vacuous(string query)
    {
        if (Environment.GetEnvironmentVariable("KUSTO_URL") is null) return; // no emulator: skip
        var f = new Finding("q.kql", "kql", "test", 1, 1, [new Layer(0, query.Length, Encoding.Raw)], query, null);
        var r = Rewriter.Rewrite(f);
        Assert.True(r.Rewritten, r.Refusal);
        var kusto = KustoClient.FromEnvironment();
        Prover.CreateTables(kusto);
        var p = Prover.Prove(r, kusto);
        Assert.True(p.Outcome == Proof.Proven, $"{p.Outcome}: {p.Detail}");
    }
}
