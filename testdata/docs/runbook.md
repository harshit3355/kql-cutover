# Runbook: app errors

Open the console logs for the app:

```kusto
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "checkout"
| where Log_s contains "Exception"
| project TimeGenerated, RevisionName_s, Log_s
```

For a quick count, run `ContainerAppConsoleLogs_CL | where Log_s has "error" | count` instead.
