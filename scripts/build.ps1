param([string]$OutputDirectory = 'dist')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$packageVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
Push-Location $repo
try {
    $output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    $publish = Join-Path $output 'publish'
    $exe = Join-Path $output 'HoYoShared.exe'
    dotnet publish src/HoYoShared.App -c Release -r win-x64 --self-contained true -o $publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    Copy-Item -LiteralPath (Join-Path $publish 'HoYoShared.exe') -Destination $exe -Force
    $zip = Join-Path $output "HoYoShared-v$packageVersion-windows-x64.zip"
    # Package only known release inputs. An old staging folder cannot leak files.
    $inputs = @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'licenses', 'assets', 'docs') |
        ForEach-Object { Join-Path $repo $_ }
    Compress-Archive -LiteralPath (@($exe) + $inputs) -DestinationPath $zip -Force
    $checksums = foreach ($file in @($exe, $zip)) {
        $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
        "$($hash.Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
    }
    Set-Content -LiteralPath (Join-Path $output "SHA256SUMS.txt") -Value $checksums -Encoding utf8
} finally { Pop-Location }
