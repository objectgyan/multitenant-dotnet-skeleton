// The shared tier on Azure: every tenant in one deployment, isolated by Postgres row-level
// security, a Blob container per tenant ("tenant-<id>") and Key Vault secrets per tenant
// ("tenant-<id>--<name>").
//
// The API runs in `location`; the model runs in `modelLocation` as a Standard (regional)
// deployment. Both are limited to Canadian regions by default; see infra/README.md to widen them.
// Deploy with azd (azure.yaml).

targetScope = 'subscription'

@minLength(1)
@maxLength(40)
@description('The azd environment name, such as "dev".')
param environmentName string

@allowed(['canadacentral', 'canadaeast'])
@description('Where everything but the model runs.')
param location string = 'canadacentral'

@allowed(['canadaeast'])
@description('Where the model deployment runs and prompts are processed (Standard, regional).')
param modelLocation string = 'canadaeast'

@description('The person running azd (AZURE_PRINCIPAL_ID): seeds the platform secrets.')
param principalId string = ''

@allowed(['User', 'ServicePrincipal'])
param principalType string = 'User'

@description('Entra object IDs of the named people (or one group) who may read Application Insights and Log Analytics.')
param insightsReaderIds array = []

@allowed(['User', 'Group'])
param insightsReaderType string = 'User'

@description('Extra Postgres Entra admins for break-glass access: [{ objectId, name, type: User|Group }].')
param postgresAdmins array = []

param postgresSkuName string = 'Standard_B1ms'

@allowed(['Burstable', 'GeneralPurpose', 'MemoryOptimized'])
param postgresSkuTier string = 'Burstable'

@allowed(['Disabled', 'ZoneRedundant', 'SameZone'])
param postgresHighAvailability string = 'Disabled'

@minValue(7)
@maxValue(35)
param postgresBackupRetentionDays int = 7

@allowed(['gpt-4.1-mini', 'gpt-4o'])
param modelName string = 'gpt-4.1-mini'

@description('Model capacity in thousands of tokens per minute (Standard quota in modelLocation).')
param modelCapacity int = 50

param apiMinReplicas int = 1
param apiMaxReplicas int = 5

@description('Set by azd after the first deploy (SERVICE_API_IMAGE_NAME); a placeholder before.')
param apiImage string = ''

@description('Set by azd after the first deploy (SERVICE_WORKER_IMAGE_NAME); a placeholder before.')
param workerImage string = ''

@minValue(1)
@maxValue(3)
param workerReplicas int = 1

var placeholderImage = 'mcr.microsoft.com/k8se/quickstart:latest'
var resourceToken = toLower(uniqueString(subscription().id, environmentName))
var tags = {
  'azd-env-name': environmentName
  workload: 'multitenant-skeleton'
  tier: 'shared'
}

resource group 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-skel-${environmentName}'
  location: location
  tags: tags
}

module identities 'modules/identities.bicep' = {
  scope: group
  name: 'identities'
  params: { location: location, tags: tags, resourceToken: resourceToken }
}

module network 'modules/network.bicep' = {
  scope: group
  name: 'network'
  params: { location: location, tags: tags, resourceToken: resourceToken }
}

module monitoring 'modules/monitoring.bicep' = {
  scope: group
  name: 'monitoring'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    publisherPrincipalIds: [identities.outputs.api.principalId, identities.outputs.worker.principalId]
    readerPrincipalIds: insightsReaderIds
    readerPrincipalType: insightsReaderType
  }
}

module registry 'modules/registry.bicep' = {
  scope: group
  name: 'registry'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    pullPrincipalIds: [identities.outputs.api.principalId, identities.outputs.worker.principalId, identities.outputs.migrator.principalId]
  }
}

module secrets 'modules/secrets.bicep' = {
  scope: group
  name: 'secrets'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    apiPrincipalId: identities.outputs.api.principalId
    workerPrincipalId: identities.outputs.worker.principalId
    deployerPrincipalId: principalId
    deployerPrincipalType: principalType
  }
}

module storage 'modules/storage.bicep' = {
  scope: group
  name: 'storage'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    contributorPrincipalIds: [identities.outputs.api.principalId, identities.outputs.worker.principalId]
  }
}

module database 'modules/database.bicep' = {
  scope: group
  name: 'database'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    subnetId: network.outputs.postgresSubnetId
    privateDnsZoneId: network.outputs.postgresDnsZoneId
    migratorPrincipalId: identities.outputs.migrator.principalId
    migratorName: identities.outputs.migrator.name
    extraAdmins: postgresAdmins
    skuName: postgresSkuName
    skuTier: postgresSkuTier
    highAvailability: postgresHighAvailability
    backupRetentionDays: postgresBackupRetentionDays
  }
}

module model 'modules/model.bicep' = {
  scope: group
  name: 'model'
  params: {
    location: modelLocation
    tags: tags
    resourceToken: resourceToken
    apiPrincipalId: identities.outputs.api.principalId
    modelName: modelName
    capacity: modelCapacity
  }
}

module apps 'modules/apps.bicep' = {
  scope: group
  name: 'apps'
  params: {
    location: location
    tags: tags
    resourceToken: resourceToken
    subnetId: network.outputs.appsSubnetId
    workspaceId: monitoring.outputs.workspaceId
    registryServer: registry.outputs.loginServer
    apiIdentity: identities.outputs.api
    workerIdentity: identities.outputs.worker
    migratorIdentity: identities.outputs.migrator
    apiImage: empty(apiImage) ? placeholderImage : apiImage
    workerImage: empty(workerImage) ? placeholderImage : workerImage
    postgresHost: database.outputs.host
    postgresDatabase: database.outputs.databaseName
    platformVaultUri: secrets.outputs.platformVaultUri
    tenantVaultUri: secrets.outputs.tenantVaultUri
    blobEndpoint: storage.outputs.blobEndpoint
    insightsConnectionString: monitoring.outputs.insightsConnectionString
    modelEndpoint: model.outputs.endpoint
    modelDeployment: model.outputs.deploymentName
    modelRegion: model.outputs.region
    modelDeploymentType: model.outputs.deploymentType
    apiMinReplicas: apiMinReplicas
    apiMaxReplicas: apiMaxReplicas
    workerReplicas: workerReplicas
  }
}

// azd reads these into the environment; the hooks use them.
output AZURE_LOCATION string = location
output AZURE_RESOURCE_GROUP string = group.name
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = registry.outputs.loginServer
output API_URL string = apps.outputs.apiUrl
output API_APP_NAME string = apps.outputs.apiAppName
output WORKER_APP_NAME string = apps.outputs.workerAppName
output MIGRATE_JOB_NAME string = apps.outputs.migrateJobName
output PLATFORM_KEY_VAULT_NAME string = secrets.outputs.platformVaultName
output TENANT_KEY_VAULT_NAME string = secrets.outputs.tenantVaultName
output MODEL_ENDPOINT string = model.outputs.endpoint
output MODEL_DEPLOYMENT string = model.outputs.deploymentName
