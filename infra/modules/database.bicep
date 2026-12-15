// Azure Database for PostgreSQL Flexible Server 16, on the private subnet only, with Entra ID as
// the only way to sign in (no passwords anywhere). The migrator identity is the Entra admin: the
// migrate job uses it to create the API's role, own the tables and grant the API access, so
// row-level security applies to the API.

param location string
param tags object
param resourceToken string
param subnetId string
param privateDnsZoneId string

param migratorPrincipalId string
param migratorName string

@description('Extra Entra admins for break-glass access: [{ objectId, name, type: User|Group }].')
param extraAdmins array = []

@description('Burstable B1ms by default; General Purpose for heavier use.')
param skuName string = 'Standard_B1ms'

@allowed(['Burstable', 'GeneralPurpose', 'MemoryOptimized'])
param skuTier string = 'Burstable'

@allowed(['Disabled', 'ZoneRedundant', 'SameZone'])
param highAvailability string = 'Disabled'

@minValue(7)
@maxValue(35)
param backupRetentionDays int = 7

param storageSizeGB int = 32

resource server 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: 'psql-skel-${resourceToken}'
  location: location
  tags: tags
  sku: { name: skuName, tier: skuTier }
  properties: {
    version: '16'
    storage: { storageSizeGB: storageSizeGB, autoGrow: 'Enabled' }
    backup: { backupRetentionDays: backupRetentionDays, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: highAvailability }
    network: {
      delegatedSubnetResourceId: subnetId
      privateDnsZoneArmResourceId: privateDnsZoneId
      publicNetworkAccess: 'Disabled'
    }
    authConfig: {
      activeDirectoryAuth: 'Enabled'
      passwordAuth: 'Disabled'
      tenantId: tenant().tenantId
    }
  }
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: server
  name: 'skeleton'
  properties: { charset: 'UTF8', collation: 'en_US.utf8' }
}

resource migratorAdmin 'Microsoft.DBforPostgreSQL/flexibleServers/administrators@2024-08-01' = {
  parent: server
  name: migratorPrincipalId
  properties: {
    principalName: migratorName
    principalType: 'ServicePrincipal'
    tenantId: tenant().tenantId
  }
  dependsOn: [database]
}

// One at a time: the server accepts a single administrator change at once.
@batchSize(1)
resource admins 'Microsoft.DBforPostgreSQL/flexibleServers/administrators@2024-08-01' = [
  for admin in extraAdmins: {
    parent: server
    name: admin.objectId
    properties: {
      principalName: admin.name
      principalType: admin.type
      tenantId: tenant().tenantId
    }
    dependsOn: [migratorAdmin]
  }
]

output host string = server.properties.fullyQualifiedDomainName
output databaseName string = database.name
