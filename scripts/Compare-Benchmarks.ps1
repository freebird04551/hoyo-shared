# Keep slow pairs unless the environment monitor explicitly flagged them.
param([Parameter(Mandatory)][string[]]$Directory, [switch]$SameVersion, [string[]]$ControlDirectory)
$ErrorActionPreference = 'Stop'
function Get-SampleStatistics([double[]]$Values) {
    [Array]::Sort($Values)
    $middle = [int][Math]::Floor($Values.Length / 2)
    $median = if ($Values.Length % 2) { $Values[$middle] }
              else { ($Values[$middle - 1] + $Values[$middle]) / 2 }
    return $median, $Values[[int][Math]::Ceiling(0.95 * $Values.Length) - 1]
}
function Get-ChangePercent([double]$Before, [double]$After) {
    return [Math]::Round(100 * ($After / $Before - 1), 2)
}
function Test-Drift($Before, $After, $Limit) {
    return $After -gt $Before * $Limit -or ($aa -and $Before -gt $After * $Limit)
}

$files = Get-ChildItem -LiteralPath $Directory -File -Filter '*.json'
if (!$files) { throw 'Expected benchmark JSON files.' }
foreach ($group in ($files | Group-Object BaseName)) {
    $name = $group.Name
    $daily = $name -in 'check','fallback','unchanged','delta1'
    $required = if ($daily) { 30 } else { 10 }
    $limit = if ($daily) { 1.03 } else { 1.05 }
    $flags = [Collections.Generic.HashSet[string]]::new()
    $aa = $null
    $excluded = 0
    $pairs = @(foreach ($file in $group.Group) {
        $data = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        if ($data.name -ne $name -or (!$data.runs -and !$data.requested)) { throw "Invalid benchmark: $file" }
        if ($data.accepted -lt $data.requested) { [void]$flags.Add('incomplete') }
        if ($SameVersion -and $data.same_version -eq $false) { throw "Expected a same-DLL control: $file" }
        $same = $SameVersion -or $data.same_version
        if ($null -ne $aa -and $aa -ne $same) { throw "Separate controls from comparisons: $file" }
        $aa = $same
        # Opposite biases can cancel in a pooled control.
        if ($aa -and $group.Count -gt 1 -and (& $PSCommandPath -Directory $file.FullName -SameVersion).Review) {
            [void]$flags.Add('batch')
        }
        foreach ($pair in ($data.runs | Group-Object sample)) {
            $rows = @($pair.Group | Sort-Object candidate)
            if ($rows.outstandingAtReturn -ne 0) { [void]$flags.Add('leases') }
            if ($rows.Count -eq 1 -and $rows[0].excluded -and $data.accepted -lt $data.requested) { $excluded++; continue }
            if ($rows.Length -ne 2 -or $rows[0].candidate -ne 0 -or $rows[1].candidate -ne 1) {
                throw "Expected paired samples: $file, sample $($pair.Name)"
            }
            foreach ($field in 'metadata','requests','downloadBytes') {
                if (Test-Drift $rows[0].$field $rows[1].$field 1) { [void]$flags.Add($field) }
            }
            $positions = ($pair.Group.position -ne $null) -join ','
            if ($positions -and $positions -ne '1,2') { throw "Unexpected execution order: $file" }
            if ($rows.excluded -contains 1 -or $rows.interference -gt 0) { $excluded++; continue }
            $pair
        }
    })
    if (!$pairs.Count) {
        [pscustomobject]@{
            Scenario = $name; Mode = if ($aa) { 'AA' } else { 'AB' }; Verdict = 'Inconclusive'
            Pairs = 0; Excluded = $excluded
            BaselineMs = $null; CandidateMs = $null; MedianPct = $null; SecondVsFirstPct = $null
            BaselineP95Ms = $null; CandidateP95Ms = $null; P95Pct = $null; WorkingSetPct = $null
            Review = (@($flags) + 'samples') -join ','
        }
        continue
    }
    $before = @($pairs.Group | Where-Object candidate -EQ 0)
    $after = @($pairs.Group | Where-Object candidate -EQ 1)
    $m0, $p0 = Get-SampleStatistics $before.ms
    $m1, $p1 = Get-SampleStatistics $after.ms
    $w0, $null = Get-SampleStatistics $before.workingSet
    $w1, $null = Get-SampleStatistics $after.workingSet
    if ($after.Count -lt $required) { [void]$flags.Add('samples') }
    if (Test-Drift $m0 $m1 $limit) { [void]$flags.Add('median') }
    if (Test-Drift $p0 $p1 1.10) { [void]$flags.Add('P95') }
    if (Test-Drift $w0 $w1 1.05) { [void]$flags.Add('memory') }
    $first, $null = Get-SampleStatistics ($pairs | ForEach-Object { $_.Group[0].ms })
    $second, $null = Get-SampleStatistics ($pairs | ForEach-Object { $_.Group[1].ms })
    if ($aa -and (Test-Drift $first $second $limit)) { [void]$flags.Add('order') }
    foreach ($path in $ControlDirectory) {
        $control = Join-Path $path "$name.json"
        if (!(Test-Path -LiteralPath $control -PathType Leaf) -or (& $PSCommandPath -Directory $control -SameVersion).Review) {
            [void]$flags.Add('control')
        }
    }
    [pscustomobject]@{
        Scenario = $name
        Mode = if ($aa) { 'AA' } else { 'AB' }
        Verdict = if ($flags.Contains('control') -or $flags.Contains('incomplete')) { 'Inconclusive' }
                  elseif ($aa) { if ($flags.Count) { 'Recheck' } else { 'Stable' } }
                  elseif ($flags.Count) { 'Review' } else { 'Pass' }
        Pairs = $after.Count
        Excluded = $excluded
        BaselineMs = [Math]::Round($m0, 2)
        CandidateMs = [Math]::Round($m1, 2)
        MedianPct = Get-ChangePercent $m0 $m1
        SecondVsFirstPct = Get-ChangePercent $first $second
        BaselineP95Ms = [Math]::Round($p0, 2)
        CandidateP95Ms = [Math]::Round($p1, 2)
        P95Pct = Get-ChangePercent $p0 $p1
        WorkingSetPct = Get-ChangePercent $w0 $w1
        Review = $flags -join ','
    }
}
