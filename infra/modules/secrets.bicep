// Two Key Vaults, both RBAC-only with purge protection:
// * platform: the session and export link signing keys ("platform--..." secrets), read by the
//   API and the worker, seeded by the deploying person's postprovision hook;
// * tenants: each tenant's own secrets ("tenant-<id>--<name>", such as its webhook signing key),
//   read by the API only.

param location string
param tags object
param resourceToken string
param apiPrincipalId string
param workerPrincipalId string

@description('Who seeds the platform secrets (the person running azd). Empty to skip.')
param deployerPrincipalId string = ''

@allowed(['User', 'ServicePrincipal'])
param deployerPrincipalType string = 'User'

// Built-in role definition IDs (Key Vault Secrets User and Officer), not secrets.
var secretsUser = '4633458b-17de-408a-b874-0445c86b69e6' // gitleaks:allow
var secretsOfficer = 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7' // gitleaks:allow

resource platform 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-skel-p-${resourceToken}'
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enablePurgeProtection: true
    softDeleteRetentionInDays: 90
    publicNetworkAccess: 'Enabled'
  }
}

resource tenants 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-skel-t-${resourceToken}'
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enablePurgeProtection: true
    softDeleteRetentionInDays: 90
    publicNetworkAccess: 'Enabled'
  }
}

resource platformReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: platform
  name: guid(platform.id, apiPrincipalId, secretsUser)
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUser)
  }
}

resource workerPlatformReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: platform
  name: guid(platform.id, workerPrincipalId, secretsUser)
  properties: {
    principalId: workerPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUser)
  }
}

resource tenantReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: tenants
  name: guid(tenants.id, apiPrincipalId, secretsUser)
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUser)
  }
}

resource deployer 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerPrincipalId)) {
  scope: platform
  name: guid(platform.id, deployerPrincipalId, secretsOfficer)
  properties: {
    principalId: deployerPrincipalId
    principalType: deployerPrincipalType
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsOfficer)
  }
}

output platformVaultName string = platform.name
output platformVaultUri string = platform.properties.vaultUri
output tenantVaultName string = tenants.name
output tenantVaultUri string = tenants.properties.vaultUri
