// Parameters from the azd environment (`azd env set NAME value`). Arrays are JSON strings, for
// example: azd env set SKEL_INSIGHTS_READER_IDS '["<object id>"]'
using 'main.bicep'

param environmentName = readEnvironmentVariable('AZURE_ENV_NAME', 'dev')
param location = readEnvironmentVariable('AZURE_LOCATION', 'canadacentral')
param principalId = readEnvironmentVariable('AZURE_PRINCIPAL_ID', '')
param principalType = readEnvironmentVariable('AZURE_PRINCIPAL_TYPE', 'User') == 'ServicePrincipal' ? 'ServicePrincipal' : 'User'

// Named people (or one group) who may read Application Insights and Log Analytics.
param insightsReaderIds = json(readEnvironmentVariable('SKEL_INSIGHTS_READER_IDS', '[]'))
param insightsReaderType = readEnvironmentVariable('SKEL_INSIGHTS_READER_TYPE', 'User') == 'Group' ? 'Group' : 'User'

// Break-glass Postgres admins: [{ "objectId": "...", "name": "...", "type": "User" }].
param postgresAdmins = json(readEnvironmentVariable('SKEL_POSTGRES_ADMINS', '[]'))

// Sizing; the defaults suit a small shared deployment.
param postgresSkuName = readEnvironmentVariable('SKEL_POSTGRES_SKU', 'Standard_B1ms')
param postgresSkuTier = readEnvironmentVariable('SKEL_POSTGRES_TIER', 'Burstable') == 'GeneralPurpose'
  ? 'GeneralPurpose'
  : readEnvironmentVariable('SKEL_POSTGRES_TIER', 'Burstable') == 'MemoryOptimized' ? 'MemoryOptimized' : 'Burstable'
param postgresHighAvailability = readEnvironmentVariable('SKEL_POSTGRES_HA', 'Disabled') == 'ZoneRedundant'
  ? 'ZoneRedundant'
  : readEnvironmentVariable('SKEL_POSTGRES_HA', 'Disabled') == 'SameZone' ? 'SameZone' : 'Disabled'
param postgresBackupRetentionDays = int(readEnvironmentVariable('SKEL_POSTGRES_BACKUP_DAYS', '7'))
param modelName = readEnvironmentVariable('SKEL_MODEL_NAME', 'gpt-4.1-mini') == 'gpt-4o' ? 'gpt-4o' : 'gpt-4.1-mini'
param modelCapacity = int(readEnvironmentVariable('SKEL_MODEL_CAPACITY', '50'))
param apiMinReplicas = int(readEnvironmentVariable('SKEL_API_MIN_REPLICAS', '1'))
param apiMaxReplicas = int(readEnvironmentVariable('SKEL_API_MAX_REPLICAS', '5'))
param workerReplicas = int(readEnvironmentVariable('SKEL_WORKER_REPLICAS', '1'))

// The images azd last deployed, so a re-provision keeps them.
param apiImage = readEnvironmentVariable('SERVICE_API_IMAGE_NAME', '')
param workerImage = readEnvironmentVariable('SERVICE_WORKER_IMAGE_NAME', '')
