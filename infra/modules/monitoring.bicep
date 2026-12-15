// Log Analytics and Application Insights. Local (key) auth is off, so telemetry is only sent by
// identities with "Monitoring Metrics Publisher", and only the named people can read it:
// "Monitoring Reader" on Application Insights and "Log Analytics Reader" on the workspace.
// Telemetry carries IDs, counts and durations, never message content.

param location string
param tags object
param resourceToken string

@description('Identities that send telemetry (the API).')
param publisherPrincipalIds array

@description('Entra object IDs of the people (or a group) allowed to read telemetry.')
param readerPrincipalIds array

@allowed(['User', 'Group'])
param readerPrincipalType string = 'User'

param retentionInDays int = 30

var monitoringMetricsPublisher = '3913510d-42f4-4e42-8a64-420c390055eb'
var monitoringReader = '43d0d8ad-25c7-4714-9337-8ba259a9fe05'
var logAnalyticsReader = '73c42c96-874c-492b-b04d-ab87d138a893'

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-skel-${resourceToken}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: retentionInDays
    features: {
      // Readers need rights on the resource whose logs they query, not just the workspace.
      enableLogAccessUsingOnlyResourcePermissions: true
      disableLocalAuth: true
    }
  }
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-skel-${resourceToken}'
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspace.id
    DisableLocalAuth: true
    DisableIpMasking: false
  }
}

resource publishers 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for principalId in publisherPrincipalIds: {
    scope: insights
    name: guid(insights.id, principalId, monitoringMetricsPublisher)
    properties: {
      principalId: principalId
      principalType: 'ServicePrincipal'
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringMetricsPublisher)
    }
  }
]

resource insightsReaders 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for principalId in readerPrincipalIds: {
    scope: insights
    name: guid(insights.id, principalId, monitoringReader)
    properties: {
      principalId: principalId
      principalType: readerPrincipalType
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringReader)
    }
  }
]

resource workspaceReaders 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for principalId in readerPrincipalIds: {
    scope: workspace
    name: guid(workspace.id, principalId, logAnalyticsReader)
    properties: {
      principalId: principalId
      principalType: readerPrincipalType
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', logAnalyticsReader)
    }
  }
]

output workspaceId string = workspace.id

// Names the resource only: with local auth off it can't be used to send telemetry without a
// token for an identity that has "Monitoring Metrics Publisher".
output insightsConnectionString string = insights.properties.ConnectionString
