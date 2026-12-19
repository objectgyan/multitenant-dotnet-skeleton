// The Container Apps environment on the apps subnet, the API (public HTTPS ingress), the worker
// (no ingress) and the migrate job. Each runs as its own managed identity, and no setting holds a
// credential:
// Postgres, Key Vault, Storage, the model and Application Insights all take Entra ID tokens for
// that identity (AZURE_CLIENT_ID tells DefaultAzureCredential which one).

param location string
param tags object
param resourceToken string
param subnetId string
param workspaceId string
param registryServer string

param apiIdentity object
param workerIdentity object
param migratorIdentity object

@description('The image azd last deployed; a placeholder until the first deploy.')
param apiImage string

@description('The worker image azd last deployed; a placeholder until the first deploy.')
param workerImage string

param postgresHost string
param postgresDatabase string
param platformVaultUri string
param tenantVaultUri string
param blobEndpoint string
param insightsConnectionString string

param modelEndpoint string
param modelDeployment string
param modelRegion string
param modelDeploymentType string

param apiMinReplicas int = 1
param apiMaxReplicas int = 5
param workerReplicas int = 1

// No password: with Postgres__EntraAuthentication the app signs in with an Entra token.
var postgres = 'Host=${postgresHost};Database=${postgresDatabase}'

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-skel-${resourceToken}'
  location: location
  tags: tags
  properties: {
    vnetConfiguration: { infrastructureSubnetId: subnetId, internal: false }
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
    // Logs go through diagnostic settings below, so no workspace key is needed.
    appLogsConfiguration: { destination: 'azure-monitor' }
    zoneRedundant: false
  }
}

resource environmentLogs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  scope: environment
  name: 'to-log-analytics'
  properties: {
    workspaceId: workspaceId
    logs: [
      { category: 'ContainerAppConsoleLogs', enabled: true }
      { category: 'ContainerAppSystemLogs', enabled: true }
    ]
  }
}

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-skel-api'
  location: location
  tags: union(tags, { 'azd-service-name': 'api' })
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${apiIdentity.id}': {} } }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      registries: [{ server: registryServer, identity: apiIdentity.id }]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'AZURE_CLIENT_ID', value: apiIdentity.clientId }
            { name: 'ConnectionStrings__Skeleton', value: '${postgres};Username=${apiIdentity.name};Ssl Mode=Require' }
            { name: 'Postgres__EntraAuthentication', value: 'true' }
            { name: 'KeyVault__PlatformUri', value: platformVaultUri }
            { name: 'KeyVault__Uri', value: tenantVaultUri }
            { name: 'Storage__ServiceUri', value: blobEndpoint }
            { name: 'Model__Endpoint', value: modelEndpoint }
            { name: 'Model__Deployment', value: modelDeployment }
            { name: 'Model__Region', value: modelRegion }
            { name: 'Model__DeploymentType', value: modelDeploymentType }
            // Ingress is the only way in, so the nearest X-Forwarded-For hop is the client.
            { name: 'ForwardedHeaders__Enabled', value: 'true' }
            // The API's own public address, for the links the export-link command prints.
            { name: 'Links__BaseUrl', value: 'https://ca-skel-api.${environment.properties.defaultDomain}/' }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: insightsConnectionString }
          ]
          probes: [
            { type: 'Liveness', httpGet: { path: '/healthz', port: 8080 }, periodSeconds: 30 }
            { type: 'Readiness', httpGet: { path: '/healthz', port: 8080 }, periodSeconds: 10 }
          ]
        }
      ]
      scale: {
        minReplicas: apiMinReplicas
        maxReplicas: apiMaxReplicas
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '50' } } }]
      }
    }
  }
}

// The tenant jobs (README checkpoint 12): webhook events, booking exports and the retention
// purge, each once per tenant as that tenant. No ingress, nothing listens. It connects to Postgres
// as its own role, never the owner's, and writes Blob storage; it signs nothing, so it holds no
// Key Vault access at all, and no model access.
resource worker 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-skel-worker'
  location: location
  tags: union(tags, { 'azd-service-name': 'worker' })
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${workerIdentity.id}': {} } }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      registries: [{ server: registryServer, identity: workerIdentity.id }]
    }
    template: {
      containers: [
        {
          name: 'worker'
          image: workerImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'DOTNET_ENVIRONMENT', value: 'Production' }
            { name: 'AZURE_CLIENT_ID', value: workerIdentity.clientId }
            { name: 'ConnectionStrings__Skeleton', value: '${postgres};Username=${workerIdentity.name};Ssl Mode=Require' }
            { name: 'Postgres__EntraAuthentication', value: 'true' }
            { name: 'Storage__ServiceUri', value: blobEndpoint }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: insightsConnectionString }
          ]
        }
      ]
      scale: { minReplicas: workerReplicas, maxReplicas: workerReplicas }
    }
  }
}

// Runs the API image with "migrate" as the migrator (the database's Entra admin) after each
// deploy: creates the API's and the worker's Postgres roles, migrates, and grants both table
// access. Started by the postdeploy hook with the API's current image.
resource migrate 'Microsoft.App/jobs@2024-03-01' = {
  name: 'caj-skel-migrate'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${migratorIdentity.id}': {} } }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 600
      replicaRetryLimit: 1
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      registries: [{ server: registryServer, identity: migratorIdentity.id }]
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: apiImage
          args: ['migrate']
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'AZURE_CLIENT_ID', value: migratorIdentity.clientId }
            { name: 'ConnectionStrings__SkeletonMigrations', value: '${postgres};Username=${migratorIdentity.name};Ssl Mode=Require' }
            { name: 'Postgres__EntraAuthentication', value: 'true' }
            // Each role is bound to its identity's object ID, not just its name.
            { name: 'Postgres__AppRoles', value: '${apiIdentity.name}=${apiIdentity.principalId},${workerIdentity.name}=${workerIdentity.principalId}' }
          ]
        }
      ]
    }
  }
}

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output apiAppName string = api.name
output workerAppName string = worker.name
output migrateJobName string = migrate.name
