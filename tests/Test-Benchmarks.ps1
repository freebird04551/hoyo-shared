# Exercise the comparison without running a timed workload.
$ErrorActionPreference = 'Stop'
$path = Join-Path ([IO.Path]::GetTempPath()) ("benchmark-" + [guid]::NewGuid().ToString('N') + ".json")
$compare = "$PSScriptRoot/../scripts/Compare-Benchmarks.ps1"
$rows = foreach ($i in 1..11) {
    foreach ($version in 0, 1) {
        @{ sample = $i; candidate = $version; position = $version + 1; ms = 100; workingSet = 256
           outstandingAtReturn = 0; metadata = 0; requests = 1; downloadBytes = 32; interference = 0; excluded = 0 }
    }
}
$data = @{ name = [IO.Path]::GetFileNameWithoutExtension($path); requested = 10; accepted = 10; runs = $rows }
try {
    $rows[0].interference = 1
    $rows[1].ms = 9000
    $rows[1].suspectedDisk = 1
    $rows[1].outstandingAtReturn = 1
    $rows[2].suspectedDisk = 1
    $rows[3].ms = 200
    $data | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    $result = & $compare -Directory $path
    if ($result.Pairs -ne 10 -or $result.Excluded -ne 1 -or $result.CandidateP95Ms -ne 200 -or
        $result.Review -notmatch 'leases') { throw 'Expected whole-pair exclusion without hiding slow runs or leaks.' }
    if ($result.Suspected -ne 1 -or $result.FilteredPairs -ne 9 -or $result.FilteredCandidateP95Ms -ne 100 -or
        $result.Review -notmatch 'P95') { throw 'Suspicion must filter both sides only in the secondary statistics.' }

    $rows[3].suspectedDisk = 1
    $data.runs = @($rows[2], $rows[3])
    $data.accepted = $data.requested = 1
    $data | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    $result = & $compare -Directory $path -SameVersion
    if ($result.Pairs -ne 1 -or $result.Suspected -ne 1 -or $result.FilteredPairs -ne 0 -or $null -ne $result.FilteredCandidateMs -or
        $null -ne $result.FilteredP95Pct) { throw 'All-suspect batch produced filtered timings.' }

    $data.accepted = 0
    $data.runs = @($rows[0])
    $rows[0].excluded = 1
    $data | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    $result = & $compare -Directory $path
    if ($result.Pairs -or $result.Verdict -ne 'Inconclusive') { throw 'Timeout produced a verdict.' }
    'PASS benchmark pair filtering, suspected disk activity and timeout'
} finally { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
