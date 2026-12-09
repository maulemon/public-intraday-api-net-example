# Shared by Start-BinApi.ps1, Stop-BinApi.ps1, Get-BinApiStatus.ps1 (dot-sourced). All guards live in binapi-az.sh.
$script:Sub = '39c00be2-0553-4124-b50b-9f29eb647dd8'
$script:Rg  = 'rsg-euwe-np-binary-poc'

function Get-GitBash {
    $candidates = @('C:\Program Files\Git\bin\bash.exe')
    $exec = & git --exec-path 2>$null          # <root>\mingw64\libexec\git-core
    if ($exec) { $candidates += (Join-Path (Split-Path (Split-Path (Split-Path $exec))) 'bin\bash.exe') }
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $found) { throw "Git Bash (bash.exe) not found; install Git for Windows. Tried: $($candidates -join ', ')" }
    $found
}

# Runs binapi-az.sh <args> through Git Bash and returns its exit code.
function Invoke-BinApiAz {
    $bash = Get-GitBash
    $sh = (Join-Path $PSScriptRoot 'binapi-az.sh').Replace([string][char]92, '/')
    & $bash $sh @args | Out-Host
    $LASTEXITCODE
}
