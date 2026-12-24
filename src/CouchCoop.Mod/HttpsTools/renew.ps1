[CmdletBinding()]
param(
    # Optional explicit path to the file holding the Cloudflare cfut_ API token (or containing its path).
    [string]$KeyFile = '',
    [switch]$Force,
    [switch]$ForceDirectIp,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

# Python lookup order: explicit env override, local venv (manual layout), sibling venv under %LOCALAPPDATA%\CouchCoop (installed layout).
$pyCandidates = @()
if ($env:COUCHCOOP_ACME_PYTHON) { $pyCandidates += $env:COUCHCOOP_ACME_PYTHON }
$pyCandidates += (Join-Path $PSScriptRoot 'acme-env\Scripts\python.exe')
$pyCandidates += (Join-Path (Split-Path $PSScriptRoot -Parent) 'acme-env\Scripts\python.exe')
$python = $pyCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $python) { throw "ACME Python environment missing. Tried: $($pyCandidates -join ', '). Set COUCHCOOP_ACME_PYTHON." }

# Token file lookup: -KeyFile -> COUCHCOOP_CF_TOKEN_FILE -> local token-file.txt pointer (first line is path to key file, or token file itself).
$httpsDir = Join-Path $env:LOCALAPPDATA 'CouchCoop\https'
$resolvedKeyFile = $KeyFile
if (-not $resolvedKeyFile -and $env:COUCHCOOP_CF_TOKEN_FILE) { $resolvedKeyFile = $env:COUCHCOOP_CF_TOKEN_FILE }
if (-not $resolvedKeyFile) {
    $pointer = Join-Path $httpsDir 'token-file.txt'
    if (Test-Path -LiteralPath $pointer) {
        $pointerText = [IO.File]::ReadAllText($pointer).Trim()
        if ($pointerText -and (Test-Path -LiteralPath $pointerText)) { $resolvedKeyFile = $pointerText }
    }
}

if ($DryRun) { Write-Host "[dry-run] resolved KeyFile=$resolvedKeyFile" }
$scriptArgs = @((Join-Path $PSScriptRoot 'renew.py'))
if ($resolvedKeyFile) { $scriptArgs += @('--key-file', $resolvedKeyFile) }
if ($Force) { $scriptArgs += '--force' }
if ($ForceDirectIp) { $scriptArgs += '--force-direct-ip' }
if ($DryRun) { $scriptArgs += '--dry-run' }

& $python @scriptArgs
if ($LASTEXITCODE -ne 0) { throw "One or more certificate steps failed (exit $LASTEXITCODE). See output above." }
