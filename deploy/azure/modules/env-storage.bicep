// Deployed at the existing environment's RG: adds the control share of one env as SMB storage.
param environmentName string
param storageAccountName string
param storageResourceGroup string
param shareName string

resource cae 'Microsoft.App/managedEnvironments@2025-01-01' existing = {
  name: environmentName
}

resource st 'Microsoft.Storage/storageAccounts@2025-01-01' existing = {
  name: storageAccountName
  scope: resourceGroup(storageResourceGroup)
}

// Child resource without a tags property.
resource mount 'Microsoft.App/managedEnvironments/storages@2025-01-01' = {
  parent: cae
  name: shareName
  properties: {
    azureFile: {
      accountName: storageAccountName
      accountKey: st.listKeys().keys[0].value
      shareName: shareName
      accessMode: 'ReadWrite'
    }
  }
}
