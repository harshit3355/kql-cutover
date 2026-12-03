# Benchmark: frozen corpus, IaC formats

5909 queries found in the corpus; 1112 in Terraform, Bicep, ARM/workbook JSON and .kql files; **956 distinct** (whitespace-normalized) are benchmarked.

| outcome | kql-cutover | baseline A: doc's column table as text replace | baseline B: naive sed |
|---|---|---|---|
| proven | 524 | 424 | 531 |
| vacuous | 173 | 176 | 200 |
| no change needed | 3 | 0 | 0 |
| refused | 212 | 0 | 0 |
| not equivalent | 1 | 15 | 8 |
| rewrite fails | 0 | 148 | 24 |
| original fails | 43 | 68 | 68 |
| not attempted | 0 | 125 | 125 |
| harness error | 0 | 0 | 0 |
| **wrong** (not equivalent + rewrite fails) | **1** | **163** | **32** |

Where kql-cutover refused, baseline B (naive sed) got: not attempted 122, vacuous 33, original fails 25, proven 15, rewrite fails 10, not equivalent 7.

Refusal reasons (kql-cutover):

- 112: the text does not parse as KQL
- 42: the query already reads both the legacy and the new table (a compatibility query); drop the legacy branch by hand
- 11: X is not a known column of ContainerAppConsoleLogs_CL and has no counterpart in ContainerAppConsoleLogs
- 10: no reference to a legacy table resolves (the name appears only in a string or comment)
- 5: the query is assembled by an ARM template expression at deploy time; rewrite it by hand
- 5: X has no counterpart in ContainerAppSystemLogs (microsoft/azure-container-apps#1885)
- 5: X (the collector's event time) has no counterpart; use TimeGenerated
- 4: Type holds the table name, which changes from ContainerAppConsoleLogs_CL to ContainerAppConsoleLogs
- 3: X is not a known column of ContainerAppSystemLogs_CL and has no counterpart in ContainerAppSystemLogs
- 3: X came from dynamicJsonColumns, which the Azure Monitor destination drops; parse it from Log, e.g. parse_json(Log).event.code
- 3: the query reads the table's schema (getschema), which changes by design; check it by hand
- 3: embedded in unparseable JSON; edit it by hand (it may be assembled at run time)
- 2: calls the alias X, whose saved search could not be rewritten
- 1: X came from dynamicJsonColumns, which the Azure Monitor destination drops; parse it from Log, e.g. parse_json(Log).event
- 1: Type holds the table name, which changes from ContainerAppSystemLogs_CL to ContainerAppSystemLogs
- 1: X is not a column of the table it is used on, so the legacy query never matches it; a rewrite would change the result
- 1: the rewritten query does not type-check against the new table
