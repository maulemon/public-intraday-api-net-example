// One Container App per env (A1, A34). Stopped = runningStatus Stopped (stop API); Bicep cannot set it, so binapi-az.sh stops the app after every deploy.
param location string
param tags object
@allowed(['mt', 'prod'])
param envName string
param image string
param environmentId string
param registryServer string
param identityId string
param identityClientId string
param vaultUri string
param storageBlobUrl string
@description('Prod only (TODO-D-PRODURL until known).')
param ssoUrl string = ''
param pmdHost string = ''
param stompHost string = ''

var isProd = envName == 'prod'

var secretNames = [
  'bpmd-username'
  'bpmd-password'
  'stomp-username'
  'stomp-password'
]

// A34: only the Azure deltas; back-off, silence, STOMP, startup commands, trading come from the profile.
var commonEnv = [
  { name: 'BINARY_API_SETTINGS', value: '/app/appsettings.unattended.example.json' }
  { name: 'BINARY_API_CONTROL_DIR', value: '/control' }
  { name: 'BINARY_API_RECORDING_DIR', value: '/data/sessions' }
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  { name: 'BinaryApi__Environment', value: isProd ? 'Production' : 'MemberTest' }
  { name: 'BinaryApi__Control__PollIntervalMs', value: '1000' }
  { name: 'BinaryApi__Recording__RotateMinutes', value: '15' }
  { name: 'BinaryApi__Recording__CompressClosedSegments', value: 'false' }
  { name: 'BinaryApi__Recording__Upload__Enabled', value: 'true' }
  { name: 'BinaryApi__Recording__Upload__AccountUrl', value: storageBlobUrl }
  { name: 'BinaryApi__Recording__Upload__Container', value: 'recordings' }
  { name: 'BinaryApi__Recording__Upload__Prefix', value: 'env=${envName}/host=azure' }
  { name: 'BinaryApi__Recording__Upload__DeleteLocalAfterUpload', value: 'true' }
  { name: 'BinaryApi__Guards__MinFreeDiskMb', value: '0' }
  { name: 'BinaryApi__Guards__CriticalFreeDiskMb', value: '0' }
  { name: 'BinaryApi__Username', secretRef: 'bpmd-username' }
  { name: 'BinaryApi__Password', secretRef: 'bpmd-password' }
  { name: 'BinaryApi__Stomp__Username', secretRef: 'stomp-username' }
  { name: 'BinaryApi__Stomp__Password', secretRef: 'stomp-password' }
]

var prodEnv = [
  { name: 'BinaryApi__SsoUrl', value: ssoUrl }
  { name: 'BinaryApi__Pmd__Host', value: pmdHost }
  { name: 'BinaryApi__Stomp__Host', value: stompHost }
]

resource app 'Microsoft.App/containerApps@2025-01-01' = {
  name: 'ca-binapi-${envName}'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  properties: {
    environmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Single'
      registries: [
        { server: registryServer, identity: identityId }
      ]
      secrets: [for s in secretNames: {
        name: s
        keyVaultUrl: '${vaultUri}secrets/${envName}-${s}'
        identity: identityId
      }]
    }
    template: {
      containers: [
        {
          name: 'binapi'
          image: image
          env: isProd ? concat(commonEnv, prodEnv) : commonEnv
          resources: { cpu: json('1.0'), memory: '2Gi' }
          volumeMounts: [
            { volumeName: 'control', mountPath: '/control' }
            { volumeName: 'data', mountPath: '/data' }
          ]
        }
      ]
      scale: { minReplicas: 1, maxReplicas: 1 } // constant, no rules; stop/start API toggles it
      volumes: [
        { name: 'control', storageType: 'AzureFile', storageName: 'control-${envName}' }
        { name: 'data', storageType: 'EmptyDir' }
      ]
    }
  }
}
