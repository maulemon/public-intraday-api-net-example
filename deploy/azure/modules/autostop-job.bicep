// Hourly job (cron '7 * * * *', at :07): STOPS an app through the stop API once its stopAt tag (ISO-8601 UTC) has passed,
// and removes the tag only after the app reads runningStatus Stopped (A14). It does not scale anything.
param location string
param tags object
param environmentId string
param identityId string
param identityClientId string

var script = '''
set -uo pipefail
az login --identity --client-id "$AZURE_CLIENT_ID" --only-show-errors -o none || exit 1
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
apps=$(az resource list -g "$RG" --subscription "$SUB" --resource-type Microsoft.App/containerApps --only-show-errors   --query "[?tags.stopAt].[id,tags.stopAt]" -o tsv) || exit 1
stopped() {  # up to ~60 s for runningStatus Stopped
  for _ in 1 2 3 4 5 6; do
    [ "$(az rest --method get --url "${ARM%/}$1?api-version=2024-03-01" --query properties.runningStatus -o tsv --only-show-errors)" = Stopped ] && return 0
    sleep "${POLL_S:-10}"
  done
  return 1
}
rc=0
while IFS=$'\t' read -r id stopAt; do
  [ -n "$id" ] || continue
  if [[ ! "$stopAt" > "$now" ]]; then
    echo "stopping $id (stopAt $stopAt, now $now)"
    if az rest --method post --url "${ARM%/}${id}/stop?api-version=2024-03-01" --only-show-errors -o none && stopped "$id"; then
      az tag update --resource-id "$id" --operation Delete --tags stopAt --only-show-errors -o none || { echo "tag removal failed: $id"; rc=1; }
    else
      echo "stop failed or not Stopped yet: $id (stopAt kept, the next run retries)"; rc=1
    fi
  fi
done <<<"$apps"
exit $rc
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
            { name: 'ARM', value: environment().resourceManager }
          ]
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
        }
      ]
    }
  }
}
