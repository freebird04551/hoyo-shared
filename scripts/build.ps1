$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location $repo
try {
    dotnet run --project tests/GenshinShared.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    dotnet run --project tests/GenshinShared.UiTests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'UI regression tests failed.' }
    dotnet publish src/GenshinShared.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist/publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item -LiteralPath dist/publish/GenshinShared.exe -Destination dist/GenshinShared.exe -Force
    $packageDir = Join-Path $repo 'dist/package'
    New-Item -ItemType Directory -Force $packageDir | Out-Null
    Copy-Item -LiteralPath dist/GenshinShared.exe,README.md,LICENSE,THIRD_PARTY_NOTICES.md -Destination $packageDir -Force
    Copy-Item -LiteralPath licenses -Destination $packageDir -Recurse -Force
    Copy-Item -LiteralPath assets -Destination $packageDir -Recurse -Force
    $zip = Join-Path $repo 'dist/GenshinShared-v0.2.0-beta.2-windows-x64.zip'
    Compress-Archive -Path "$packageDir/*" -DestinationPath $zip -Force
    $checksums = foreach ($file in @('dist/GenshinShared.exe', 'dist/GenshinShared-v0.2.0-beta.2-windows-x64.zip')) {
        $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
        "$($hash.Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    Set-Content -LiteralPath dist/SHA256SUMS.txt -Value $checksums -Encoding utf8
} finally { Pop-Location }
