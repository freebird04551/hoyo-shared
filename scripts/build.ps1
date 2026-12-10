$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$packageVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
Push-Location $repo
try {
    dotnet run --project tests/GenshinShared.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    dotnet run --project tests/GenshinShared.UiTests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'UI regression tests failed.' }
    dotnet publish src/GenshinShared.App -c Release -r win-x64 --self-contained true -o dist/publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item -LiteralPath dist/publish/GenshinShared.exe -Destination dist/GenshinShared.exe -Force
    $zip = Join-Path $repo "dist/GenshinShared-v$packageVersion-windows-x64.zip"
    # Package only known release inputs. An old staging folder cannot leak files.
    $inputs = @('dist/GenshinShared.exe', 'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'licenses', 'assets') |
        ForEach-Object { Join-Path $repo $_ }
    Compress-Archive -LiteralPath $inputs -DestinationPath $zip -Force
    $checksums = foreach ($file in @((Join-Path $repo 'dist/GenshinShared.exe'), $zip)) {
        $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
        "$($hash.Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    Set-Content -LiteralPath dist/SHA256SUMS.txt -Value $checksums -Encoding utf8
} finally { Pop-Location }
