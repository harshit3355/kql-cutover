# kql-cutover

Moves KQL off the legacy Azure Container Apps log tables, and proves each rewrite on the free local
Kusto emulator.

Container Apps' Log Analytics logging destination is now a legacy option
([microsoft/azure-container-apps#1812](https://github.com/microsoft/azure-container-apps/issues/1812)).
It wrote `ContainerAppConsoleLogs_CL` and `ContainerAppSystemLogs_CL` through the HTTP Data Collector
API. The Azure Monitor destination writes `ContainerAppConsoleLogs` and `ContainerAppSystemLogs`
instead, and the columns change: suffixes go (`Log_s` becomes `Log`), types change (`Count_d` is a
real, `Count` an int), and some columns have no counterpart at all. Every alert rule, workbook, saved
search and runbook query on the old tables has to move. Microsoft's migration guide does it by hand
and warns that a text search alone isn't enough.

kql-cutover does it in three steps:

1. **scan** finds every query on a legacy table in Terraform, Bicep, ARM and workbook JSON, YAML,
   `.kql` files, Markdown and program code, with file, line, column and resource path. It follows
   saved-search function aliases, so a query that calls an alias over a legacy table is found too.
2. **rewrite** changes each query on Kusto.Language's semantic model, not by text replace: only
   references that resolve to a legacy table or column are renamed, with a conversion where the type
   changes. Anything it can't move safely is refused with the reason. `--write` edits only the
   changed characters, through each file's own string escaping (HCL heredocs and `${}`, Bicep
   `'''`, JSON-in-JSON workbooks, YAML block scalars), and updates the alert's `dimension`,
   `metric_measure_column` and `resource_id_column` when an output column is renamed.
3. **prove** runs the old query on the legacy table and the new query on the new table, over the
   same synthetic rows on the Kusto emulator, and compares the results row for row.

Write-up on Medium: [163 Broken vs 1: Moving KQL Off Legacy Container Apps Tables](https://medium.com/@harshitnagila555/163-broken-vs-1-moving-kql-off-legacy-container-apps-tables-08ba9b70ccc6)

## Who hit this

- [microsoft/azure-container-apps#1885](https://github.com/microsoft/azure-container-apps/issues/1885)
  (open, 2026-11-10): the portal's own job "System" logs link fails on the new table, because
  `ExecutionName` doesn't exist there.
- [hashicorp/terraform-provider-azurerm#28293](https://github.com/hashicorp/terraform-provider-azurerm/issues/28293)
  (open): an alert on a table that doesn't exist yet fails to create, and `skip_query_validation`
  doesn't help. Turning validation off is also how a broken query ships unnoticed.
- [microsoft/azure-container-apps#1069](https://github.com/microsoft/azure-container-apps/issues/1069)
  (closed, 2024): a Container Apps job used the wrong log syntax after switching destinations.
- Migration issues in public repositories:
  [dotnet/arcade-services#6801](https://github.com/dotnet/arcade-services/issues/6801),
  [destiny-evidence/destiny-repository#966](https://github.com/destiny-evidence/destiny-repository/issues/966),
  [joergjo/kubeup#14](https://github.com/joergjo/kubeup/issues/14),
  [augusto-romero-arango/Bitakora.ControlAsistencia#1532](https://github.com/augusto-romero-arango/Bitakora.ControlAsistencia/issues/1532).

## Quick start

The code is public for reading; for permission to use it, open an issue.

Needs the .NET 10 SDK and Docker (x64 with AVX2, which GitHub-hosted runners have).

```sh
# The Kusto emulator. ACCEPT_EULA=Y accepts Microsoft's emulator terms
# (https://aka.ms/adx.emulator.license): read them first.
docker run -d --name kusto -e ACCEPT_EULA=Y -m 4g -p 8080:8080 \
  mcr.microsoft.com/azuredataexplorer/kustainer-linux@sha256:18dd7204ddadcfc775a3eac5cfe728de359b5374adc2199cb282248ba8be59c6

dotnet build src/KqlCutover -c Release
alias kql-cutover='dotnet run --project src/KqlCutover -c Release --no-build --'

kql-cutover scan testdata             # exit 2: legacy queries found
kql-cutover rewrite testdata          # dry run: what changes, what is refused and why
kql-cutover prove testdata            # exit 3 if any rewrite is not equivalent

kql-cutover rewrite path/to/your/repo --write   # then edit your own files in place
```

`prove` talks to `KUSTO_URL` (default `http://127.0.0.1:8080`; on Windows with WSL use
`127.0.0.1`, not `localhost`). It creates the four tables in the emulator's default database and
reseeds them for every query, so point it at a throwaway emulator, never a real cluster.

On the fixtures, `prove` gives (abridged):

```text
testdata/arm/workbook.json:19:28  [json] Microsoft.Insights/workbooks: $.resources[0].properties.serializedData => $.items[0].content.query
    proven: 11 identical rows
testdata/arm/workbook.json:34:25  [json] Microsoft.Insights/scheduledQueryRules: $.resources[1].properties.criteria.allOf[0].query
    refused: the query is assembled by an ARM template expression at deploy time; rewrite it by hand
testdata/bicep/alerts.bicep:16:21  [bicep] resource errors 'Microsoft.Insights/scheduledQueryRules' > properties > criteria > allOf > query
    proven: 4 identical rows
testdata/terraform/alerts.tf:16:1  [hcl] resource "azurerm_monitor_scheduled_query_rules_alert_v2" "errors" > criteria > query
    proven: 1 identical rows
testdata/terraform/alerts.tf:72:32  [hcl] resource "azurerm_monitor_scheduled_query_rules_alert_v2" "panics" > criteria > query
    no change needed
...
13 proven, 3 refused, 1 no change needed
```

The `panics` alert calls the saved-search alias `AppConsoleLogs`: once the alias's own query is
rewritten, its output columns are the same, so the caller needs no change.

## How a query is rewritten

A legacy column maps by rule, because legacy schemas vary between workspaces: `Name_s`, `_g`, `_d`,
`_b` or `_t` becomes `Name` when the new table has it. Where the type changes, the rewrite keeps the
old type, so comparisons and arithmetic behave as before: `ContainerGroupId_g` becomes
`toguid(ContainerGroupId)` and `Count_d` becomes `todouble(Count)`; where such a column is also an
output (`project`, `summarize by`), it's written as `ContainerGroupId = toguid(ContainerGroupId)`.
The report lists each output column that changes name, because whatever reads the result (an alert
dimension, a workbook column setting) has to follow.

Refused, with the reason in the output:

| what | why |
|---|---|
| text that isn't KQL, or is built at run time | ARM template expressions, strings assembled in program code, unparseable JSON |
| a query that already reads both tables | a compatibility query: drop the legacy branch by hand |
| `ExecutionName_s` (system logs) | no counterpart in the new table ([#1885](https://github.com/microsoft/azure-container-apps/issues/1885)) |
| `_timestamp_d` | the collector's event time; use `TimeGenerated` |
| `Type` | it holds the table name, which changes |
| `MG`, `ManagementGroupName`, `Computer`, `RawData` | Data Collector API columns with no counterpart |
| `Log_*_s` columns from `dynamicJsonColumns` | the Azure Monitor destination drops them; the refusal suggests `parse_json(Log)` instead |
| any other unknown column | no rule maps it |
| a legacy column used on a table that doesn't have it | the legacy query never matched it (in a `union isfuzzy=true` branch it silently returns nothing), so any rewrite changes the result |
| `getschema` | the output is the schema, which changes by design |
| a rewrite that doesn't type-check against the new table | Kusto.Language finds new errors |
| a query calling an alias whose output columns change | rewrite the alias, then its callers |

Two cases come with a warning instead:
- `ContainerJobName_s` becomes `JobName`, which is common practice but not in Microsoft's
  documentation.
- `union withsource=`, `find` and `search` put the table name itself in a column, so its values
  change from `ContainerAppConsoleLogs_CL` to `ContainerAppConsoleLogs`. The rewrite is still the
  right one; whatever filters on those values has to follow.

Template placeholders are handled, not refused: Terraform `${}` and `%{}`, Bicep `${}`, Grafana
`$__timeFilter`, workbook `{TimeRange}` and `{Param}`, `__TOKEN__` and `{0}` survive the rewrite
unchanged. For parsing and for the emulator they're replaced by stand-ins of the right shape (a
datetime, a timespan, a `between` range), the same on both sides.

## Benchmark

**Corpus.** GitHub code search for both legacy table names, split by file extension, every hit
pinned by blob SHA: 2,820 files (2,607 distinct blobs) from 1,220 public repositories, frozen in
`corpus/manifest.jsonl` (pointers only; `python corpus/fetch.py download` fetches the same bytes).
Markdown is partial: code search returns at most 1,000 of its 1,764 hits. The scanner finds 5,909
queries in it. The benchmark takes the 1,112 in Terraform, Bicep, ARM/workbook JSON and `.kql`
files, **956 distinct** after whitespace normalization.

**Contenders.** Each query is rewritten three ways, and all three are judged by the same emulator
check:
- **kql-cutover**.
- **Baseline A**, Microsoft's migration guide applied as a text replace: the two table names and the
  five columns the guide maps (`ContainerAppName_s`, `RevisionName_s`, `ContainerName_s`, `Stream_s`,
  `Log_s`).
- **Baseline B**, the naive sed: drop `_CL` and every `_s`, `_g`, `_d` suffix.

The baselines never refuse. They skip only what can't be rewritten as text at all (it doesn't parse
as KQL, is built by an ARM expression or in program code, or reaches the table through an alias):
"not attempted".

| outcome | kql-cutover | baseline A: the guide's columns | baseline B: naive sed |
|---|---|---|---|
| proven equivalent | **524** | 424 | 531 |
| vacuous (no rows on either side) | 173 | 176 | 200 |
| no change needed | 3 | 0 | 0 |
| refused, with the reason | 212 | 0 | 0 |
| not equivalent | 1 | 15 | 8 |
| rewrite fails on the new table | 0 | 148 | 24 |
| original can't be checked | 43 | 68 | 68 |
| not attempted | 0 | 125 | 125 |
| **wrong** (not equivalent + rewrite fails) | **1** | **163** | **32** |

How to read it:
- **Wrong** is what a cutover ships broken. A not-equivalent rewrite returns different rows and
  nothing flags it; a rewrite that fails on the new table surfaces when the alert is created, or
  never, if `skip_query_validation` is on. The guide's table gets 163 wrong; 148 of them fail
  outright, because the queries use columns beyond the five it lists. The naive sed gets 32 wrong;
  a suffix strip can't see that `ContainerGroupId_g` was a guid and `ContainerGroupId` is a string,
  that `Count_d` was a real and `Count` is an int, or that a column has no counterpart.
- kql-cutover's one not-equivalent case was checked by hand and is a tie, not a rewrite error: the
  query ends in `arg_max(TimeGenerated, ...) by area`, and two rows for the same area share the
  latest timestamp, so the engine may return either. The rewrite renames every column correctly.
- Baseline B proves 7 more queries than kql-cutover, but 15 of its 531 are queries kql-cutover
  refuses. On the 744 queries kql-cutover rewrites, the sed proves 516 to its 524, and gets 15
  wrong to its 1.
- **Refused** (212): 112 texts that don't parse as KQL (prose, shell, fragments), 42 compatibility
  queries, 14 unknown columns, 10 names that appear only in strings or comments, 5 ARM expressions,
  5 `ExecutionName_s`, 5 `_timestamp_d`, 5 `Type`, 4 `dynamicJsonColumns` columns, 3 `getschema`,
  3 unparseable JSON, 2 calls to an alias that can't be rewritten, 1 column used on a table that
  doesn't have it, 1 that doesn't type-check. The full list is in `bench/RESULTS.md`.
- **Vacuous** (173) means both sides return no rows on the synthetic data, so the check says
  nothing. A rough tagging puts most of them on filters the seed rows don't reach: text pulled out
  with regex, `parse` or `extract` (66), template placeholders filled with stand-in values (64),
  count thresholds of 10 or more (36), windows of a few minutes (23); a query can be in several.
- **Original can't be checked** (43): the original query itself doesn't run in the check (it reads
  other Log Analytics tables or functions, or has placeholders no stand-in value makes valid), so
  there is nothing to compare.

Rerun it: `python corpus/fetch.py download`, start the emulator, then
`kql-cutover bench corpus/manifest.jsonl corpus/raw bench/RESULTS.md`. The output is counts only:
no third-party query text, and no timings.

## Limits

- **Proven means equal on synthetic data**, not a formal proof. Besides a fixed base set, the rows
  are built from each query's own literals: one row per string literal (in every string column and
  in the log text, also as JSON for the fields the query reads), and one row that satisfies every
  `column == "literal"` predicate at once, repeated ten times inside one five-minute bin so count
  thresholds can fire; when the query reads JSON out of the log (`parse_json(Log_s).status >= 500`),
  that row's log is a JSON object with every field the query reads, set to the values its
  predicates want. A query whose logic the data still never reaches returns no rows on either side:
  that is reported as **vacuous**, not as proven. Both sides run with the same `query_now`, so
  `now()` and `ago()` mean the same instant.
- **Only the query engine is checked.** Log Analytics behaviour outside it isn't modelled: the time
  window an alert rule or workbook injects, `_ResourceId`-scoped access, row limits. Both queries
  run under the same conditions, so the comparison is fair, but it says nothing about those.
- `workspace("...")` is bound to the local table on both sides, so the table and column rewrite is
  proven and the cross-workspace routing isn't.
- Two tables only: the Container Apps console and system logs. Other `_CL` or `AzureDiagnostics`
  migrations aren't covered.
- Downstream edits cover Terraform and Bicep alert rules in the same resource. Anything else that
  reads a renamed output column (a dashboard, a script, an ARM template's dimensions) is listed in
  the report and must be updated by hand.
- Nothing is checked against a real Log Analytics workspace: the tool and its tests run on the
  emulator and synthetic data only.

## Licences

- **This repository**: all rights reserved; see [LICENSE](LICENSE).
- **Kusto emulator** (Kustainer): Microsoft's evaluation terms allow internal use only, bar
  redistribution, and bar disclosing benchmark results of the emulator. So here it's a correctness
  oracle only: CI pulls it from Microsoft's registry with `ACCEPT_EULA=Y`, this repository never ships
  it, and nothing here publishes its timings or performance. The benchmark counts are of
  kql-cutover's own rewrites.
- **Kusto.Language**: source under Apache-2.0
  ([microsoft/Kusto-Query-Language](https://github.com/microsoft/Kusto-Query-Language)); the NuGet
  package `Microsoft.Azure.Kusto.Language` comes under the Azure Data Explorer SDK terms, which allow
  using it to develop and test applications and distributing it inside them.

## Layout

| path | what |
|---|---|
| `src/KqlCutover` | the CLI: scanner (`Formats/`, `Codec.cs`, `Placeholders.cs`), `Rewriter.cs`, `Writer.cs`, `Prover.cs`, `Bench.cs` |
| `tests/KqlCutover.Tests` | unit tests, plus emulator tests that run when `KUSTO_URL` is set |
| `testdata` | one fixture per format |
| `corpus` | the frozen benchmark corpus: `manifest.jsonl` points at public files by blob SHA |
| `bench/RESULTS.md` | the latest benchmark output |
| `.github/workflows/ci.yml` | build, tests and a CLI smoke test against the emulator as a service container |
