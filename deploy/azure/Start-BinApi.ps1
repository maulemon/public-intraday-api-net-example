<#
.SYNOPSIS  Starts ca-binapi-<env> for a limited time (binapi-az.sh start), then shows its status. Costs money: run it only with Mau's go.
.EXAMPLE   .\Start-BinApi.ps1 -Env mt -Minutes 60
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][ValidateSet('mt', 'prod')][string]$Env,
    [Parameter(ParameterSetName = 'Days')][ValidateRange(1, 30)][int]$Days = 1,
    [Parameter(ParameterSetName = 'Minutes', Mandatory)][ValidateRange(1, 43200)][int]$Minutes
)
. "$PSScriptRoot\BinApi-Common.ps1"
$span = if ($PSCmdlet.ParameterSetName -eq 'Minutes') { "minutes=$Minutes" } else { "days=$Days" }
if ($Env -eq 'mt') { Write-Warning 'No local client with the MT users while ca-binapi-mt runs (one session per user, shared login budget).' }
if (-not $PSCmdlet.ShouldProcess("ca-binapi-$Env", "binapi-az.sh start $Env $span")) { return }
$rc = Invoke-BinApiAz start $Env $span
if ($rc -ne 0) { exit $rc }
exit (Invoke-BinApiAz status $Env)
