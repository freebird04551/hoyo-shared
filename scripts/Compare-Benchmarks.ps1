# Read paired --benchmark output. Pool individual runs (including slow runs), never averages of medians.
param([Parameter(Mandatory)][string[]]$Directory)
$ErrorActionPreference = 'Stop'
function Get-MedianValue([double[]]$Values) {
    [Array]::Sort($Values)
    $middle = [int][Math]::Floor($Values.Length / 2)
    if ($Values.Length % 2) { return $Values[$middle] }
    return ($Values[$middle - 1] + $Values[$middle]) / 2
}
function Get-TailValue([double[]]$Values) {
    [Array]::Sort($Values)
    return $Values[[int][Math]::Ceiling(0.95 * $Values.Length) - 1]
}
function Get-ChangePercent([double]$Before, [double]$After) {
    return [Math]::Round(100 * ($After / $Before - 1), 2)
}

$files = foreach ($path in $Directory) {
    Get-ChildItem -LiteralPath $path -File -Filter '*.json'
}
if (!$files) { throw 'Expected benchmark JSON files.' }
foreach ($group in ($files | Group-Object BaseName)) {
    $name = $group.Name
    $daily = $name -in 'check','fallback','unchanged','delta1'
    $required = if ($daily) { 30 } else { 10 }
    $limit = if ($daily) { 1.03 } else { 1.05 }
    $flags = [Collections.Generic.HashSet[string]]::new()
    $runs = foreach ($file in $group.Group) {
        $data = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        if ($data.name -ne $name -or !$data.runs) { throw "Invalid benchmark: $file" }
        foreach ($pair in ($data.runs | Group-Object sample)) {
            $rows = @($pair.Group | Sort-Object candidate)
            if ($rows.Length -ne 2 -or $rows[0].candidate -ne 0 -or $rows[1].candidate -ne 1) {
                throw "Expected paired samples: $file, sample $($pair.Name)"
            }
            foreach ($field in 'metadata','requests','downloadBytes') {
                if ($rows[1].$field -gt $rows[0].$field) { [void]$flags.Add($field) }
            }
            if ($rows[1].outstandingAtReturn -ne 0) { [void]$flags.Add('leases') }
            $rows
        }
    }
    $before = @($runs | Where-Object candidate -EQ 0)
    $after = @($runs | Where-Object candidate -EQ 1)
    $m0 = Get-MedianValue $before.ms
    $m1 = Get-MedianValue $after.ms
    $p0 = Get-TailValue $before.ms
    $p1 = Get-TailValue $after.ms
    $w0 = Get-MedianValue $before.workingSet
    $w1 = Get-MedianValue $after.workingSet
    if ($after.Count -lt $required) { [void]$flags.Add('samples') }
    if ($m1 -gt $limit * $m0) { [void]$flags.Add('median') }
    if ($p1 -gt 1.10 * $p0) { [void]$flags.Add('P95') }
    if ($w1 -gt 1.05 * $w0) { [void]$flags.Add('memory') }
    [pscustomobject]@{
        Scenario = $name
        Pairs = $after.Count
        BaselineMs = [Math]::Round($m0, 2)
        CandidateMs = [Math]::Round($m1, 2)
        MedianPct = Get-ChangePercent $m0 $m1
        P95Pct = Get-ChangePercent $p0 $p1
        WorkingSetPct = Get-ChangePercent $w0 $w1
        Review = $flags -join ','
    }
}
