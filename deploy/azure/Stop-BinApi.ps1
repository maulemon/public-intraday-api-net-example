<#
.SYNOPSIS  Stops ca-binapi-<env> (binapi-az.sh stop: stop API, waits for Stopped and no replica). Always allowed.
.EXAMPLE   .\Stop-BinApi.ps1 -Env all
#>
[CmdletBinding(SupportsShouldProcess)]
param([Parameter(Mandatory)][ValidateSet('mt', 'prod', 'all')][string]$Env)
. "$PSScriptRoot\BinApi-Common.ps1"
$envs = if ($Env -eq 'all') { 'mt', 'prod' } else { $Env }
$worst = 0
foreach ($e in $envs) {
    if (-not $PSCmdlet.ShouldProcess("ca-binapi-$e", "binapi-az.sh stop $e")) { continue }
    $rc = Invoke-BinApiAz stop $e
    if ($rc -gt $worst) { $worst = $rc }
}
exit $worst
