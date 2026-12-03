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
}
