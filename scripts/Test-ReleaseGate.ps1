$ErrorActionPreference = 'Stop'
$gate = Join-Path $PSScriptRoot 'Test-ReleaseReadiness.ps1'
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$root = [IO.Path]::GetFullPath((Join-Path $temporaryRoot ('HoYoSharedGateTests-' + [Guid]::NewGuid().ToString('N'))))
if (!$root.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected gate test root.' }
New-Item -ItemType Directory -Path $root | Out-Null
$file = Join-Path $root 'status.json'
try {
    $status = Get-Content -LiteralPath (Join-Path (Split-Path $PSScriptRoot -Parent) 'docs\release-status.json') -Raw | ConvertFrom-Json
    $version = [version]$status.target_version
    $stable = $version.ToString()
    $different = '{0}.{1}.{2}' -f $version.Major, $version.Minor, ($version.Build + 1)
    $status | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $file
    & $gate -Version ($stable + '-rc.1') -StatusFile $file
    $blocked = $false
    try { & $gate -Version $stable -StatusFile $file } catch { $blocked = $true }
    if (!$blocked) { throw 'Incomplete acceptance did not block stable publication.' }
    foreach ($check in $status.checks) { $check.status = 'passed'; $check.evidence = 'isolated gate-test fixture' }
    $status.stable_clients = @([pscustomobject]@{game_id='genshin';channel='cn';update_and_login='passed';evidence='isolated gate-test fixture'})
    $status | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $file
    & $gate -Version $stable -StatusFile $file
    $blocked = $false
    try { & $gate -Version $different -StatusFile $file } catch { $blocked = $true }
    if (!$blocked) { throw 'Version mismatch did not block stable publication.' }
    Write-Host 'PASS Release gates accept candidates, reject incomplete evidence, accept a complete isolated fixture, and reject a mismatched stable version.'
} finally { Remove-Item -LiteralPath $root -Recurse -Force }
