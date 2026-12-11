$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (!(New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this isolated VHD test from an administrator PowerShell terminal.'
}
$repo = Split-Path $PSScriptRoot -Parent
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
if ((New-Object IO.DriveInfo([IO.Path]::GetPathRoot($temporaryRoot))).AvailableFreeSpace -lt 3GB) {
    throw 'The host temporary volume needs at least 3 GiB free; it is never the disk-full target.'
}
$testRoot = [IO.Path]::GetFullPath((Join-Path $temporaryRoot ('HoYoSharedVhd-' + [Guid]::NewGuid().ToString('N'))))
if (!$testRoot.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or $testRoot.Contains('"') -or $testRoot.Contains("`n")) { throw 'Invalid VHD test path.' }
New-Item -ItemType Directory -Path $testRoot | Out-Null
$image = Join-Path $testRoot 'test.vhdx'
$label = 'HS-Test-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$letter = @('Z','Y','X','W','V','U') | Where-Object { !(Test-Path -LiteralPath ($_ + ':\')) } | Select-Object -First 1
if (!$letter) { throw 'No unused test drive letter available.' }
$script = Join-Path $testRoot 'create.txt'
@(
    ('create vdisk file="' + $image + '" maximum=128 type=expandable'),
    ('select vdisk file="' + $image + '"'),
    'attach vdisk', 'create partition primary',
    ('format fs=ntfs quick label="' + $label + '"'),
    ('assign letter=' + $letter), 'exit'
) | Set-Content -LiteralPath $script -Encoding ascii
try {
    diskpart /s $script | Out-File -LiteralPath (Join-Path $testRoot 'diskpart.log')
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create the isolated test VHD.' }
    $disk = Get-DiskImage -ImagePath $image | Get-Disk
    $volumes = @($disk | Get-Partition | Get-Volume | Where-Object FileSystemLabel -EQ $label)
    if ($volumes.Count -ne 1 -or $volumes[0].DriveLetter -ne $letter -or $disk.Size -gt 256MB) { throw 'Test VHD identity does not match.' }
    Push-Location $repo
    try {
        dotnet build tests/HoYoShared.Tests -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Low-disk test build failed.' }
        dotnet tests/HoYoShared.Tests/bin/Release/net10.0-windows/HoYoShared.Tests.dll --low-disk-volume ($letter + ':\HoYoSharedReleaseTest')
        if ($LASTEXITCODE -ne 0) { throw 'Real low-disk test failed.' }
    } finally { Pop-Location }
} finally {
    if (Test-Path -LiteralPath $image) {
        $mounted = Get-DiskImage -ImagePath $image
        if ($mounted.Attached) { Dismount-DiskImage -ImagePath $image }
        if ((Get-DiskImage -ImagePath $image).Attached) { throw 'Test VHD is still attached; retained its files.' }
    }
    if ([IO.Path]::GetFullPath($testRoot).StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
