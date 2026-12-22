param([string]$Exe = "$PSScriptRoot/../src/HoYoShared.App/bin/Release/net10.0-windows/HoYoShared.exe")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if (Get-Process -Name HoYoShared -ErrorAction SilentlyContinue) { throw 'Close HoYo Shared before this test.' }
$temp = [IO.Directory]::CreateTempSubdirectory('HoYoShared-window-').FullName
$output = Join-Path $temp 'detect.json'
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
function Start-Manager([string]$options, [switch]$Wait) {
    $p = Start-Process -FilePath $Exe -ArgumentList "--root `"$root`" $options" -WindowStyle Hidden -PassThru
    $processes.Add($p)
    if (!$Wait) { return $p }
    if (!$p.WaitForExit(15000) -or $p.ExitCode) { throw "Launch failed or timed out: $options" }
}
function Wait-WindowState([scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (!(& $condition)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out waiting for $condition" }
        Start-Sleep -Milliseconds 100
    }
}
try {
    $root = [IO.Directory]::CreateDirectory("$temp/workspace").FullName
    @{ layout_version = 4; game_id = 'genshin'; languages = @('zh-cn')
       clients = @(@{ id = 'cn'; directory = (Join-Path $temp 'client') }) } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$root/settings.json" -Encoding utf8
    $pair = @(Start-Manager; Start-Manager)
    Wait-WindowState { $pair.HasExited -contains $true }
    $first, $second = $pair | Sort-Object HasExited
    if ($first.HasExited -or $second.ExitCode) { throw 'Concurrent launch failed.' }
    Wait-WindowState { $first.Refresh(); $first.MainWindowHandle -ne 0 }
    $window = [Windows.Automation.AutomationElement]::FromHandle($first.MainWindowHandle)
    $pattern = $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
    $field = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'work')
    Wait-WindowState { $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $field).Current.IsEnabled }
    $editor = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $field).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $editor.SetValue("$root-edited")
    $pattern.SetWindowVisualState('Minimized')
    Wait-WindowState { $pattern.Current.WindowVisualState -eq 'Minimized' }
    Start-Manager '--game starrail' -Wait
    Wait-WindowState { $pattern.Current.WindowVisualState -ne 'Minimized' }
    if ($first.HasExited -or $editor.Current.Value -ne "$root-edited") { throw 'Repeat launch lost the original window or edits.' }
    'PASS concurrent launches share one window and restore it with unsaved edits'
    Start-Manager "--detect --output `"$output`"" -Wait
    if ((Get-Content $output -Raw | ConvertFrom-Json).work_root -ne $root) { throw 'CLI was blocked.' }
    'PASS CLI runs independently'
    $editor.SetValue($root)
    $pattern.Close()
    Wait-WindowState { $first.HasExited }
    $next = Start-Manager
    Wait-WindowState { $next.Refresh(); $next.MainWindowHandle -ne 0 -and $next.MainWindowTitle -like 'HoYo Shared *' }
    'PASS a new window opens after exit'
} finally {
    foreach ($p in $processes) {
        if (!$p.HasExited) { $null = $p.CloseMainWindow(); if (!$p.WaitForExit(5000)) { $p.Kill(); $p.WaitForExit() } }
        $p.Dispose()
    }
    [IO.Directory]::Delete($temp, $true)
}
