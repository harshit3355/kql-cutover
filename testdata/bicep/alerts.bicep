param appName string
param workspaceId string
param location string = resourceGroup().location

resource errors 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'app-errors'
  location: location
  properties: {
    scopes: [workspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    severity: 2
    criteria: {
      allOf: [
        {
          query: '''
ContainerAppConsoleLogs_CL
| where Log_s has "error"
| summarize ErrorCount = count() by ContainerAppName_s
'''
          timeAggregation: 'Total'
          metricMeasureColumn: 'ErrorCount'
          operator: 'GreaterThan'
          threshold: 5
        }
      ]
    }
  }
}

// Restarts of one app; the name comes from a parameter.
resource restarts 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'app-restarts'
  location: location
  properties: {
    scopes: [workspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT30M'
    severity: 3
    criteria: {
      allOf: [
        {
          query: 'ContainerAppSystemLogs_CL | where ContainerAppName_s == \'${appName}\' | where Reason_s == \'BackOff\' | count'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 3
        }
      ]
    }
  }
}

resource search 'Microsoft.OperationalInsights/workspaces/savedSearches@2020-08-01' = {
  name: 'workspace/app-logs'
  properties: {
    category: 'Container Apps'
    displayName: 'App console logs'
    functionAlias: 'BicepAppLogs'
    query: 'ContainerAppConsoleLogs_CL | project TimeGenerated, Log_s, ContainerAppName_s'
  }
}
