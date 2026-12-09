<#
.SYNOPSIS  binapi-az.sh status, plus CPU, memory and restarts of the last 30 minutes next to the configured limits. Read-only.
.EXAMPLE   .\Get-BinApiStatus.ps1 -Env all
#>
param([ValidateSet('mt', 'prod', 'all')][string]$Env = 'all')
. "$PSScriptRoot\BinApi-Common.ps1"

function Get-Series($metrics, $name, $field) {
    $m = $metrics.value | Where-Object { $_.name.value -eq $name }
    @($m.timeseries.data | ForEach-Object { $_.$field } | Where-Object { $null -ne $_ })
}

$worst = 0
foreach ($e in $(if ($Env -eq 'all') { 'mt', 'prod' } else { $Env })) {
    $rc = Invoke-BinApiAz status $e
    if ($rc -gt $worst) { $worst = $rc }
    $app = "ca-binapi-$e"   # the metrics block is printed even when status failed (e.g. the client does not answer)
    $id = Get-BinApiId $e
    if (-not $id) { Write-Warning "$app`: no resource id (not deployed, or the lookup failed); metrics skipped"; continue }
    $info = az containerapp show --ids $id --only-show-errors `
        --query '{cpu:properties.template.containers[0].resources.cpu, mem:properties.template.containers[0].resources.memory}' -o json | ConvertFrom-Json
    $m = az monitor metrics list --resource $id --only-show-errors --metric UsageNanoCores WorkingSetBytes `
        --interval PT5M --offset 30m --aggregation Average Maximum -o json | ConvertFrom-Json
    $r = az monitor metrics list --resource $id --only-show-errors --metric RestartCount `
        --interval PT5M --offset 30m --aggregation Total -o json | ConvertFrom-Json
    $cpuMax = Get-Series $m 'UsageNanoCores' 'maximum'; $cpuAvg = Get-Series $m 'UsageNanoCores' 'average'
    $memMax = Get-Series $m 'WorkingSetBytes' 'maximum'; $memAvg = Get-Series $m 'WorkingSetBytes' 'average'
    $restarts = Get-Series $r 'RestartCount' 'total'
    "{0} last 30 min (limits: cpu {1}, memory {2})" -f $app, $info.cpu, $info.mem
    if ($cpuMax.Count -and $memMax.Count) {
        "  cpu    avg {0:N0} m, max {1:N0} m" -f (($cpuAvg | Measure-Object -Average).Average / 1e6), (($cpuMax | Measure-Object -Maximum).Maximum / 1e6)
        "  memory avg {0:N0} MiB, max {1:N0} MiB" -f (($memAvg | Measure-Object -Average).Average / 1MB), (($memMax | Measure-Object -Maximum).Maximum / 1MB)
    } else { '  no cpu/memory data (stopped, or no samples yet)' }
    "  restarts {0}" -f [int](($restarts | Measure-Object -Sum).Sum)
}
exit $worst
