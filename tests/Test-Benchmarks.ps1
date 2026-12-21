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
    $rows[1].outstandingAtReturn = 1
    $rows[3].ms = 200
    $data | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    $result = & $compare -Directory $path
    if ($result.Pairs -ne 10 -or $result.Excluded -ne 1 -or $result.CandidateP95Ms -ne 200 -or
        $result.Review -notmatch 'leases') { throw 'Expected whole-pair exclusion without hiding slow runs or leaks.' }

    $data.accepted = 0
    $data.runs = @($rows[0])
    $rows[0].excluded = 1
    $data | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    $result = & $compare -Directory $path
    if ($result.Pairs -or $result.Verdict -ne 'Inconclusive') { throw 'Timeout produced a verdict.' }
    'PASS benchmark pair filtering and timeout'
} finally { Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue }
