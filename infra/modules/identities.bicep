// One user-assigned identity per workload, so each gets only its own roles. The names double as
// their Postgres role names, which must be lowercase letters, digits and underscores.

param location string
param tags object
param resourceToken string

resource api 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'skel_api_${resourceToken}'
  location: location
  tags: tags
}

resource migrator 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'skel_migrator_${resourceToken}'
  location: location
  tags: tags
}

output api object = { id: api.id, name: api.name, clientId: api.properties.clientId, principalId: api.properties.principalId }
output migrator object = { id: migrator.id, name: migrator.name, clientId: migrator.properties.clientId, principalId: migrator.properties.principalId }
