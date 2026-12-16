# Stub dotnet only. The real build script packages and verifies the Release assembly.
$ErrorActionPreference = 'Stop'
if ($MyInvocation.InvocationName -eq '.') { throw 'Run this test as a script.' }
$target = Join-Path $PSScriptRoot ('.release-test-' + [guid]::NewGuid().ToString('N'))
$marker = Join-Path $target 'HoYoShared.exe'
function dotnet($verb, $o) {
    Set-Variable LASTEXITCODE 0 -Scope 1
    if (Test-Path -LiteralPath $target) { throw 'Occupied output reached dotnet.' }
    if ($verb -eq 'run' -and $args -like '*UiTests') { return 'PASS fixture', '1 UI regression tests passed.' }
    if ($verb -eq 'run') { return 'PASS fixture', '1 tests passed.' }
    if ($verb -ne 'publish') { return }
    New-Item -ItemType Directory -Path $o, $target | Out-Null
    Copy-Item 'src/HoYoShared.App/bin/Release/net10.0-windows/HoYoShared.dll' (Join-Path $o 'HoYoShared.exe')
    [IO.File]::WriteAllText($marker, 'original')
}
try {
    foreach ($phase in 'during packaging', 'before build') {
        try { & "$PSScriptRoot/../scripts/build.ps1" -OutputDirectory $target | Out-Null; throw 'Unexpected publication.' }
        catch [IO.IOException] { if ($phase -ne 'during packaging' -or $_.Exception.GetBaseException().HResult -ne 0x800700B7) { throw } }
        catch { if ($phase -ne 'before build' -or $_.Exception.Message -notlike 'Release destination already exists:*') { throw } }
        if ([IO.File]::ReadAllText($marker) -cne 'original' -or @(Get-ChildItem -LiteralPath $target -Force).Count -ne 1) {
            throw 'The existing package was modified.'
        }
        "PASS Release collision preserves the original package ($phase)"
    }
} finally {
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    if (Test-Path -LiteralPath $target) { [IO.Directory]::Delete($target) }
}
