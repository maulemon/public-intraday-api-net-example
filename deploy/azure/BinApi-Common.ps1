# Shared by Start-BinApi.ps1, Stop-BinApi.ps1, Get-BinApiStatus.ps1 (dot-sourced). All guards live in binapi-az.sh.

function Get-GitBash {
    $candidates = @('C:\Program Files\Git\bin\bash.exe')
    $exec = & git --exec-path 2>$null          # <root>\mingw64\libexec\git-core
    if ($exec) { $candidates += (Join-Path (Split-Path (Split-Path (Split-Path $exec))) 'bin\bash.exe') }
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $found) { throw "Git Bash (bash.exe) not found; install Git for Windows. Tried: $($candidates -join ', ')" }
    $found
}

# Resource id of ca-binapi-<env> from `binapi-az.sh id` (the script owns subscription and resource group); $null when it fails.
function Get-BinApiId($e) {
    $out = & (Get-GitBash) ((Join-Path $PSScriptRoot 'binapi-az.sh').Replace([string][char]92, '/')) id $e 2>$null
    if ($LASTEXITCODE -eq 0 -and $out) { "$out".Trim() }
}

# Runs binapi-az.sh <args> through Git Bash and returns its exit code.
function Invoke-BinApiAz {
    $bash = Get-GitBash
    $sh = (Join-Path $PSScriptRoot 'binapi-az.sh').Replace([string][char]92, '/')
    & $bash $sh @args | Out-Host
    $LASTEXITCODE
}
