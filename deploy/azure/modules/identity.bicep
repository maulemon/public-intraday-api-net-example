// One user-assigned identity for registry pull, Key Vault, blobs and the auto-stop job (A1, A4).
param location string
param tags object

var identityName = 'id-binapi'
var contributorRole = 'b24988ac-6180-42a0-ab88-20f7382dd24c'

resource id 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: identityName
  location: location
  tags: tags
}

// Contributor on our RG: the auto-stop job scales the apps and removes the stopAt tag.
resource rgContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, identityName, contributorRole)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', contributorRole)
    principalId: id.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output id string = id.id
output principalId string = id.properties.principalId
output clientId string = id.properties.clientId
