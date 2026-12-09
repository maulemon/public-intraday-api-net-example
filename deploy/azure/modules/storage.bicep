// ADLS Gen2 account: `recordings` container (blobs) and the control shares (SMB, A7, A9).
param location string
param tags object
param operatorObjectId string
param identityPrincipalId string

var accountName = 'stnpbinarypoc'
var blobContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
var fileDataPrivileged = '69566ab7-960f-475b-8e7c-b3118f30c6bd'

resource st 'Microsoft.Storage/storageAccounts@2025-01-01' = {
  name: accountName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    isHnsEnabled: true
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    allowSharedKeyAccess: true // the SMB mount needs the key
  }
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2025-01-01' = {
  parent: st
  name: 'default'
}

resource recordings 'Microsoft.Storage/storageAccounts/blobServices/containers@2025-01-01' = {
  parent: blobs
  name: 'recordings'
}

resource files 'Microsoft.Storage/storageAccounts/fileServices@2025-01-01' = {
  parent: st
  name: 'default'
}

resource shares 'Microsoft.Storage/storageAccounts/fileServices/shares@2025-01-01' = [for env in ['mt', 'prod']: {
  parent: files
  name: 'control-${env}'
  properties: {
    shareQuota: 1
    accessTier: 'TransactionOptimized'
    enabledProtocols: 'SMB'
  }
}]

resource operatorBlob 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: st
  name: guid(st.id, 'operator', blobContributor)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobContributor)
    principalId: operatorObjectId
    principalType: 'User'
  }
}

resource operatorFile 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: st
  name: guid(st.id, 'operator', fileDataPrivileged)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', fileDataPrivileged)
    principalId: operatorObjectId
    principalType: 'User'
  }
}

resource identityBlob 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: st
  name: guid(st.id, 'id-binapi', blobContributor)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobContributor)
    principalId: identityPrincipalId
    principalType: 'ServicePrincipal'
  }
}

output accountName string = st.name
output blobUrl string = st.properties.primaryEndpoints.blob
