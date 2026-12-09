// Hourly job: scales an app to 0 once its stopAt tag (ISO-8601 UTC) has passed, then removes the tag (A14).
param location string
param tags object
param environmentId string
param identityId string
param identityClientId string

var script = '''
set -euo pipefail
az login --identity --client-id "$AZURE_CLIENT_ID" --only-show-errors -o none
az config set extension.use_dynamic_install=yes_without_prompt --only-show-errors -o none
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
az containerapp list -g "$RG" --subscription "$SUB" --only-show-errors \
  --query "[?tags.stopAt].[name,id,tags.stopAt]" -o tsv | while IFS=$'\t' read -r name id stopAt; do
  if [[ ! "$stopAt" > "$now" ]]; then
    echo "stopping $name (stopAt $stopAt, now $now)"
    az containerapp update -n "$name" -g "$RG" --subscription "$SUB" --only-show-errors \
      --min-replicas 0 --max-replicas 0 -o none
    az tag update --resource-id "$id" --operation Delete --tags stopAt --only-show-errors -o none
  fi
done
'''

resource job 'Microsoft.App/jobs@2025-01-01' = {
  name: 'caj-binapi-autostop'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  properties: {
    environmentId: environmentId
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 300
      replicaRetryLimit: 0
      scheduleTriggerConfig: {
        cronExpression: '7 * * * *'
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'autostop'
          image: 'mcr.microsoft.com/azure-cli'
          command: ['/bin/bash', '-c', script]
          env: [
            { name: 'AZURE_CLIENT_ID', value: identityClientId }
            { name: 'SUB', value: subscription().subscriptionId }
            { name: 'RG', value: resourceGroup().name }
          ]
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
        }
      ]
    }
  }
}
