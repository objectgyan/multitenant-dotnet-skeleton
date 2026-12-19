// Blob storage for tenant files: one container per tenant ("tenant-<id>"), created by the app.
// No shared keys or public blobs, so only the API's and the worker's identities get in. Blob soft delete stays off,
// so deleting a tenant's files really deletes them.

param location string
param tags object
param resourceToken string

@description('Identities that read and write tenant files: the API and the worker (exports).')
param contributorPrincipalIds array

var blobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'stskel${resourceToken}'
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_ZRS' }
  properties: {
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    allowCrossTenantReplication: false
    defaultToOAuthAuthentication: true
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    publicNetworkAccess: 'Enabled'
  }
}

resource contributors 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for principalId in contributorPrincipalIds: {
    scope: account
    name: guid(account.id, principalId, blobDataContributor)
    properties: {
      principalId: principalId
      principalType: 'ServicePrincipal'
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobDataContributor)
    }
  }
]

output blobEndpoint string = account.properties.primaryEndpoints.blob
