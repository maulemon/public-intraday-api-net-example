// PDDEV-11114 part 2: Binary API client in Azure (acs.md A1..A35, architecture.md §3).
targetScope = 'resourceGroup'

param location string = resourceGroup().location
@description('Entra object id of the operator (Key Vault officer, file and blob roles).')
param operatorObjectId string
@description('Full image reference; the deployed image comes from `az acr build`.')
param image string
@description('Prod endpoints: TODO-D-PRODURL until known.')
param prodSsoUrl string
param prodPmdHost string
param prodStompHost string
@description('False = first step of the two-step first deploy (no apps, no job; the Key Vault secrets must exist before the apps).')
param deployApps bool = true

var tags = {
  Product: 'PowerDesk'
  TechnicalContact: 'Maurycy Widera'
  TerraformManaged: 'No'
}
var envRg = 'rsg-euwe-poc-eventhubs'
var acrName = 'acrnoeucommonpdsk'
var acrSub = 'c0d662ae-e579-4a01-bb6a-7a796594cdef'
var acrRg = 'rsg-euwe-pdsk-shared'

resource cae 'Microsoft.App/managedEnvironments@2025-01-01' existing = {
  name: 'cae-marketdata-poc'
  scope: resourceGroup(envRg)
}

module identity 'modules/identity.bicep' = {
  name: 'identity'
  params: { location: location, tags: tags }
}

module keyvault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  params: {
    location: location
    tags: tags
    operatorObjectId: operatorObjectId
    identityPrincipalId: identity.outputs.principalId
  }
}

module storage 'modules/storage.bicep' = {
  name: 'storage'
  params: {
    location: location
    tags: tags
    operatorObjectId: operatorObjectId
    identityPrincipalId: identity.outputs.principalId
  }
}

module acrPull 'modules/acr-pull.bicep' = {
  name: 'acr-pull'
  scope: resourceGroup(acrSub, acrRg)
  params: {
    registryName: acrName
    identityPrincipalId: identity.outputs.principalId
  }
}

module envStorage 'modules/env-storage.bicep' = [for e in ['mt', 'prod']: {
  name: 'env-storage-${e}'
  scope: resourceGroup(envRg)
  params: {
    environmentName: cae.name
    storageAccountName: storage.outputs.accountName
    storageResourceGroup: resourceGroup().name
    shareName: 'control-${e}'
  }
}]

module apps 'modules/app.bicep' = [for e in ['mt', 'prod']: if (deployApps) {
  name: 'app-${e}'
  params: {
    location: location
    tags: tags
    envName: e
    image: image
    environmentId: cae.id
    registryServer: '${acrName}.azurecr.io'
    identityId: identity.outputs.id
    identityClientId: identity.outputs.clientId
    vaultUri: keyvault.outputs.vaultUri
    storageBlobUrl: storage.outputs.blobUrl
    ssoUrl: e == 'prod' ? prodSsoUrl : ''
    pmdHost: e == 'prod' ? prodPmdHost : ''
    stompHost: e == 'prod' ? prodStompHost : ''
  }
  dependsOn: [acrPull, envStorage]
}]

module autostop 'modules/autostop-job.bicep' = if (deployApps) {
  name: 'autostop-job'
  params: {
    location: location
    tags: tags
    environmentId: cae.id
    identityId: identity.outputs.id
    identityClientId: identity.outputs.clientId
  }
}
