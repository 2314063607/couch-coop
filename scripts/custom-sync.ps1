param([switch]$Rebase)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
Push-Location $repository
try {
    if ((git branch --show-current) -ne 'custom/main') { throw 'Switch to custom/main before syncing.' }
    git fetch upstream
    if ($LASTEXITCODE -ne 0) { throw 'Fetching upstream failed.' }
    git log --oneline HEAD..upstream/main
    if ($Rebase) {
        if (git status --porcelain) { throw 'Commit or stash local changes before rebasing.' }
        git rebase upstream/main
        if ($LASTEXITCODE -ne 0) { throw 'Resolve the reported rebase conflicts, or run git rebase --abort.' }
        Write-Output 'Rebase completed. Review release-dependencies.json and verify the custom changes before deployment.'
    }
} finally { Pop-Location }
