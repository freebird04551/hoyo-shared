param([string]$CertificateThumbprint = '')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$packageVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
Push-Location $repo
try {
    & (Join-Path $PSScriptRoot 'Test-ReleaseGate.ps1')
    & (Join-Path $PSScriptRoot 'Test-ReleaseReadiness.ps1') -Version $packageVersion
    dotnet run --project tests/HoYoShared.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    dotnet run --project tests/HoYoShared.UiTests -c Release
    if ($LASTEXITCODE -ne 0) { throw 'UI regression tests failed.' }
    dotnet publish src/HoYoShared.App -c Release -r win-x64 --self-contained true -o dist/publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item -LiteralPath dist/publish/HoYoShared.exe -Destination dist/HoYoShared.exe -Force
    if ($CertificateThumbprint) {
        $certificate = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $CertificateThumbprint)
        if (!$certificate.HasPrivateKey -or $certificate.EnhancedKeyUsageList.ObjectId -notcontains '1.3.6.1.5.5.7.3.3') { throw 'A code-signing certificate with its private key is required.' }
        $signature = Set-AuthenticodeSignature -LiteralPath dist/HoYoShared.exe -Certificate $certificate -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
        if ($signature.Status -ne 'Valid') { throw ('Signing failed: ' + $signature.StatusMessage) }
    }
    $zip = Join-Path $repo "dist/HoYoShared-v$packageVersion-windows-x64.zip"
    # Package only known release inputs. An old staging folder cannot leak files.
    $inputs = @('dist/HoYoShared.exe', 'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'licenses', 'assets', 'docs') |
        ForEach-Object { Join-Path $repo $_ }
    Compress-Archive -LiteralPath $inputs -DestinationPath $zip -Force
    $checksums = foreach ($file in @((Join-Path $repo 'dist/HoYoShared.exe'), $zip)) {
        $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
        "$($hash.Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    Set-Content -LiteralPath dist/SHA256SUMS.txt -Value $checksums -Encoding utf8
} finally { Pop-Location }
