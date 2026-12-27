param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$packageVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version

function Invoke-RegressionSuite([string]$Project, [string]$Summary) {
    $passed = 0
    $last = ''
    dotnet run --project $Project -c Release --no-build | ForEach-Object {
        if ($_ -clike 'PASS *') { $passed++ }
        if ($_.Trim()) { $last = $_ }
        $_
    }
    if ($LASTEXITCODE -ne 0 -or !$passed -or $last -cne "$passed $Summary") {
        throw "Regression suite failed or incomplete: $Project"
    }
}

function Assert-ReleasePackage($Exe, $Zip, $Sums, $Inputs) {
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($Exe).ProductVersion
    if (!$version -or $version.Split('+')[0] -cne $packageVersion) { throw "Unexpected EXE version: $version" }
    $lines = @(Get-Content -LiteralPath $Sums)
    if ($lines.Count -ne 2) { throw 'Invalid checksum file.' }
    $i = 0
    foreach ($file in @($Exe, $Zip)) {
        $digest = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($lines[$i++] -cne "$digest  $(Split-Path $file -Leaf)") { throw "Checksum mismatch: $file" }
    }

    $expected = @{ 'HoYoShared.exe' = $Exe }
    foreach ($inputPath in $Inputs) {
        foreach ($file in (Get-ChildItem -LiteralPath $inputPath -File -Recurse)) {
            $name = $file.FullName.Substring($repo.Length + 1).Replace('\', '/')
            $expected[$name] = $file.FullName
        }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            if (!$expected.ContainsKey($name)) { throw "Unexpected or duplicate ZIP entry: $name" }
            $stream = $entry.Open()
            try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($actual -ne (Get-FileHash -LiteralPath $expected[$name] -Algorithm SHA256).Hash) {
                throw "ZIP content mismatch: $name"
            }
            $expected.Remove($name)
        }
        if ($expected.Count) { throw "Missing ZIP entries: $($expected.Keys -join ', ')" }
    } finally { $archive.Dispose() }
}

Push-Location $repo
$preview = $env:HOYO_SHARED_PREVIEW
try {
    if (!$OutputDirectory) { $OutputDirectory = "dist/v$packageVersion" }
    $output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory).TrimEnd('\', '/')
    if (Test-Path -LiteralPath $output) { throw "Release destination already exists: $output" }
    dotnet build HoYoShared.slnx -c Release --nologo -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
    $env:HOYO_SHARED_PREVIEW = $null
    Invoke-RegressionSuite 'tests/HoYoShared.Tests' 'tests passed.'
    Invoke-RegressionSuite 'tests/HoYoShared.UiTests' 'UI regression tests passed.'

    $stage = Join-Path (Split-Path $output -Parent) ('.hoyo-build-' + [guid]::NewGuid().ToString('N'))
    $created = New-Item -Path $stage -ItemType Directory
    try {
        $publish = Join-Path $stage 'publish'
        dotnet publish src/HoYoShared.App -c Release -r win-x64 --self-contained true -o $publish --nologo -warnaserror
        if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
        $package = (New-Item -Path (Join-Path $stage 'package') -ItemType Directory).FullName
        $exe = Join-Path $package 'HoYoShared.exe'
        [IO.File]::Move((Join-Path $publish 'HoYoShared.exe'), $exe)
        $zip = Join-Path $package "HoYoShared-v$packageVersion-windows-x64.zip"
        $sums = Join-Path $package 'SHA256SUMS.txt'
        $inputs = @('README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'licenses', 'assets') |
            ForEach-Object { Join-Path $repo $_ }
        $docs = (New-Item -Path (Join-Path $stage 'docs') -ItemType Directory).FullName
        $guides = (Get-ChildItem -LiteralPath (Join-Path $repo 'docs') -Filter '*.md' -File).FullName
        Copy-Item -LiteralPath $guides -Destination $docs
        Compress-Archive -LiteralPath (@($exe) + $inputs + $docs) -DestinationPath $zip
        $checksums = foreach ($file in @($exe, $zip)) {
            $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
            "$($hash.Hash.ToLowerInvariant())  $(Split-Path $file -Leaf)"
        }
        Set-Content -LiteralPath $sums -Value $checksums -Encoding ascii
        Assert-ReleasePackage $exe $zip $sums ($inputs + $guides)
        # One same-volume rename. A concurrent publisher cannot be overwritten.
        [IO.Directory]::Move($package, $output)
        Write-Output "Verified HoYo Shared $packageVersion in $output"
    } finally {
        $dir = Get-Item -LiteralPath $created.FullName -Force
        if ($dir.FullName -eq [IO.Path]::GetFullPath($stage) -and !($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force
        }
    }
} finally {
    $env:HOYO_SHARED_PREVIEW = $preview
    Pop-Location
}
