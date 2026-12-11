param(
    [string]$Version,
    [string]$StatusFile = (Join-Path (Split-Path $PSScriptRoot -Parent) 'docs\release-status.json')
)
$ErrorActionPreference = 'Stop'
$status = Get-Content -LiteralPath $StatusFile -Raw | ConvertFrom-Json
if ($status.schema -ne 1) { throw 'Unsupported release-status schema.' }
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath (Join-Path (Split-Path $PSScriptRoot -Parent) 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version }
if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') { throw 'Invalid package version.' }
if ($Version.Contains('-')) {
    Write-Host 'Prerelease build: outstanding manual acceptance checks remain visible in docs/release-status.json.'
    return
}
$required = @('clean-windows', 'actual-low-disk', 'official-update-cycle', 'independent-files-live')
if ($status.target_version -ne $Version) { throw 'Stable release acceptance does not match the package version.' }
foreach ($id in $required) {
    $checks = @($status.checks | Where-Object id -EQ $id)
    if ($checks.Count -ne 1 -or $checks[0].status -ne 'passed' -or [string]::IsNullOrWhiteSpace($checks[0].evidence)) {
        throw "Stable release blocked: acceptance evidence missing for $id."
    }
}
if (@($status.stable_clients).Count -eq 0) { throw 'Stable release needs at least one verified client.' }
foreach ($client in $status.stable_clients) {
    if ([string]::IsNullOrWhiteSpace($client.game_id) -or [string]::IsNullOrWhiteSpace($client.channel) -or $client.update_and_login -ne 'passed' -or [string]::IsNullOrWhiteSpace($client.evidence)) {
        throw 'Stable release contains an unverified client.'
    }
}
Write-Host 'Stable release acceptance checks passed.'
