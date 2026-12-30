param location string
param environmentId string
param registryName string
param apiIdentityId string
param apiClientId string
param workerIdentityId string
param workerClientId string
param cosmosEndpoint string
param storageName string
param keyVaultUri string
param openAiSecretVersion string
param applicationInsightsConnectionString string
param imageTag string
@minLength(36)
param entraTenantId string
@minLength(36)
param entraClientId string
@minLength(1)
@maxLength(1)
param allowedObjectIds array
// Queue消費Workerは明示opt-in。実Azure起動停止検証は #9。
param deployIngestionWorker bool = false
param deployBusinessAnalysisJob bool = false
param runtimeSettings array = []
param telemetrySamplingPercentage int = 10
var commonEnv = [
  { name: 'DOTNET_ENVIRONMENT', value: 'Production' }
  { name: 'Data__Mode', value: 'Azure' }
  { name: 'Cosmos__Endpoint', value: cosmosEndpoint }
  { name: 'Cosmos__Database', value: 'dse-growth-loop' }
  { name: 'Storage__BlobEndpoint', value: 'https://${storageName}.blob.${environment().suffixes.storage}/' }
  { name: 'Storage__QueueEndpoint', value: 'https://${storageName}.queue.${environment().suffixes.storage}/' }
  { name: 'Auth__TenantId', value: entraTenantId }
  { name: 'Telemetry__SamplingPercentage', value: string(telemetrySamplingPercentage) }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: applicationInsightsConnectionString }
]
var allowedEnv = [for (id, i) in allowedObjectIds: { name: 'Auth__AllowedObjectIds__${i}', value: id }]
// API と推論を行う Worker のみ。seed にキーを渡さない。
var useOpenAi = !empty(openAiSecretVersion)
var openAiSecret = {
  name: 'openai-api-key'
  keyVaultUrl: uri(keyVaultUri, 'secrets/openai-api-key/${openAiSecretVersion}')
}
var openAiEnv = useOpenAi ? [{ name: 'OPENAI_API_KEY', secretRef: openAiSecret.name }] : []
var workerSecrets = useOpenAi ? [union(openAiSecret, { identity: workerIdentityId })] : []
var appEnv = concat(commonEnv, runtimeSettings)
var seedEnv = concat(appEnv, [{ name: 'AZURE_CLIENT_ID', value: workerClientId }])
var workerEnv = concat(seedEnv, openAiEnv)

resource api 'Microsoft.App/containerApps@2025-07-01' = {
  name: 'dse-api'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${apiIdentityId}': {} } }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      secrets: useOpenAi ? [union(openAiSecret, { identity: apiIdentityId })] : []
      ingress: { external: true, targetPort: 8080, transport: 'auto', allowInsecure: false }
      registries: [{ server: '${registryName}.azurecr.io', identity: apiIdentityId }]
    }
    template: {
      containers: [{
        name: 'api'
        image: '${registryName}.azurecr.io/dse-api:${imageTag}'
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: concat(appEnv, openAiEnv, [
          { name: 'AZURE_CLIENT_ID', value: apiClientId }
          { name: 'Auth__ClientId', value: entraClientId }
        ], allowedEnv)
        probes: [
          { type: 'Startup', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 5, failureThreshold: 60 }
          { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, initialDelaySeconds: 10, periodSeconds: 30 }
          { type: 'Readiness', httpGet: { path: '/health/live', port: 8080 }, initialDelaySeconds: 5, periodSeconds: 30 }
        ]
      }]
      scale: {
        minReplicas: 0
        maxReplicas: 1
        cooldownPeriod: 300
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '1' } } }]
      }
    }
  }
}
resource worker 'Microsoft.App/containerApps@2025-07-01' = if (deployIngestionWorker) {
  name: 'dse-worker'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${workerIdentityId}': {} } }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      secrets: workerSecrets
      registries: [{ server: '${registryName}.azurecr.io', identity: workerIdentityId }]
    }
    template: {
      containers: [{ name: 'worker', image: '${registryName}.azurecr.io/dse-worker:${imageTag}', resources: { cpu: json('0.25'), memory: '0.5Gi' }, env: workerEnv }]
      scale: {
        minReplicas: 0
        maxReplicas: 1
        pollingInterval: 60
        cooldownPeriod: 300
        rules: [{
          name: 'ingestion-queue'
          custom: {
            type: 'azure-queue'
            identity: workerIdentityId
            metadata: { accountName: storageName, queueName: 'ingestion', queueLength: '1', activationQueueLength: '0' }
          }
        }]
      }
    }
  }
}
// ダミー初期データの投入は明示的な手動実行。毎起動の上書きはしない。
resource seed 'Microsoft.App/jobs@2025-07-01' = {
  name: 'dse-seed-demo'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${workerIdentityId}': {} } }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 300
      replicaRetryLimit: 1
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      registries: [{ server: '${registryName}.azurecr.io', identity: workerIdentityId }]
    }
    template: {
      containers: [{ name: 'seed', image: '${registryName}.azurecr.io/dse-worker:${imageTag}', args: ['--seed-demo'], resources: { cpu: json('0.25'), memory: '0.5Gi' }, env: seedEnv }]
    }
  }
}
output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
// 定期実行なし、並列/自動再試行なし。実行識別子・実施者・cutoff は明示する。
resource businessAnalysis 'Microsoft.App/jobs@2025-07-01' = if (deployBusinessAnalysisJob) {
  name: 'dse-business-analysis'
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${workerIdentityId}': {} } }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      secrets: workerSecrets
      replicaTimeout: 180
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      registries: [{ server: '${registryName}.azurecr.io', identity: workerIdentityId }]
    }
    template: {
      containers: [{ name: 'analysis', image: '${registryName}.azurecr.io/dse-worker:${imageTag}', args: ['--analyze-business'], resources: { cpu: json('0.25'), memory: '0.5Gi' }, env: workerEnv }]
    }
  }
}
