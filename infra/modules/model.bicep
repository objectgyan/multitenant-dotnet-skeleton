// The Azure AI Services (Azure OpenAI) account and the model deployment the API calls. Standard
// (regional) only: prompts are processed in the deployment's own region. Global Standard and
// data-zone deployments can process prompts elsewhere, so the SKU isn't a parameter. Keys are
// off; the API signs in with its managed identity.
//
// To allow another region, add it here, to modelLocation in main.bicep and to
// ALLOWED_MODEL_REGIONS in infra/tests/check_template.py.

@allowed(['canadaeast'])
param location string

param tags object
param resourceToken string
param apiPrincipalId string

@allowed(['gpt-4.1-mini', 'gpt-4o'])
param modelName string = 'gpt-4.1-mini'

@description('Thousands of tokens per minute, within the subscription\'s Standard quota in the region.')
param capacity int = 50

var versions = {
  'gpt-4.1-mini': '2025-04-14'
  'gpt-4o': '2024-11-20'
}

var openAiUser = '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'

resource account 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'ais-skel-${resourceToken}'
  location: location
  tags: tags
  kind: 'AIServices'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: 'ais-skel-${resourceToken}'
    disableLocalAuth: true
    publicNetworkAccess: 'Enabled'
  }
}

resource deployment 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = {
  parent: account
  name: modelName
  sku: { name: 'Standard', capacity: capacity }
  properties: {
    model: { format: 'OpenAI', name: modelName, version: versions[modelName] }
    // A new model version changes behaviour, so adopt it deliberately, after an eval run.
    versionUpgradeOption: 'NoAutoUpgrade'
  }
}

resource apiUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: account
  name: guid(account.id, apiPrincipalId, openAiUser)
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', openAiUser)
  }
}

output endpoint string = account.properties.endpoint
output deploymentName string = deployment.name
output region string = location
output deploymentType string = deployment.sku.name
