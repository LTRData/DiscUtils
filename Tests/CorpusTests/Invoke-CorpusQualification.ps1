# Run one built adapter and independently reconcile its xUnit rows with a reviewed inventory.
# The report alone cannot certify test discovery, completion of both facts or runner success.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Assembly,
    [Parameter(Mandatory)][string] $Inventory,
    [Parameter(Mandatory)][string] $Reports
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$assemblyPath = (Get-Item -LiteralPath $Assembly).FullName
$inventoryPath = (Get-Item -LiteralPath $Inventory).FullName
$pin = (Get-FileHash -LiteralPath $inventoryPath).Hash
$rows = @(Get-Content -LiteralPath $inventoryPath -Encoding utf8 | ForEach-Object { ConvertFrom-Json -InputObject $_ })
if ($rows.Count -eq 0 -or $rows[0].Format -cnotmatch '^[a-z0-9_-]+$') {
    throw 'Expected a nonempty inventory for one format.'
}
$format = $rows[0].Format
$expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($row in $rows) {
    if ($row.Format -cne $format -or !$expected.Add($row.Name)) {
        throw 'Mixed formats or duplicate fixture in inventory.'
    }
}

$id = [guid]::NewGuid().ToString('N')
$root = (New-Item -ItemType Directory -Path (Join-Path $Reports $id)).FullName
$settings = @{
    DISCUTILS_CORPUS_REPORT = $root
    DISCUTILS_CORPUS_RUN_ID = $id
    "DISCUTILS_CORPUS_$($format.ToUpperInvariant())_INVENTORY" = $inventoryPath
}
$previous = @{}
try {
    foreach ($key in $settings.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $settings[$key])
    }

    Write-Host "Qualification evidence in $root"
    dotnet vstest $assemblyPath "--ResultsDirectory:$root" '--Logger:trx;LogFileName=run.trx'
    if ($LASTEXITCODE -ne 0) {
        throw "Test runner failed with exit code $LASTEXITCODE."
    }
}
finally {
    foreach ($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key])
    }
}

$files = @(Get-ChildItem -LiteralPath $root -File -Recurse -Filter completion.json)
if ($files.Count -ne 1 -or (Get-FileHash -LiteralPath $inventoryPath).Hash -cne $pin) {
    throw 'Missing or ambiguous completion evidence, or inventory changed during the run.'
}
$record = Get-Content -LiteralPath $files[0].FullName -Raw -Encoding utf8 | ConvertFrom-Json
if (([guid]$record.RunId).ToString('N') -cne $id -or $record.Format -cne $format -or
    $record.InventoryHash -cne $pin -or !$record.CorpusHash -or !$record.BaselineHash -or
    $record.Mode -cne 'qualification' -or !$record.EligibleForRunnerCheck -or
    $record.Fixtures.Count -ne $expected.Count -or !$expected.SetEquals([string[]]$record.Fixtures.Name)) {
    throw 'Run identity, execution or coverage reconciliation failed.'
}

[xml]$trx = Get-Content -LiteralPath (Join-Path $root run.trx) -Raw -Encoding utf8
$results = @($trx.TestRun.Results.UnitTestResult)
$facts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
[void]$facts.Add('SetIsComplete')
[void]$facts.Add('ListingsPassAsTheirOwnReading')
foreach ($result in $results) {
    if ($result.outcome -cne 'Passed') {
        throw "Unsuccessful or skipped row $($result.testName)."
    }
    if ($result.testName -cmatch '\.Fixture\(fixture: "([^"]+)"\)$' -and $expected.Remove($Matches[1])) {
        continue
    }
    if ($facts.Remove($result.testName.Split('.')[-1])) {
        continue
    }
    throw "Duplicate or unexpected test $($result.testName)."
}
if ($facts.Count -or $expected.Count -or $trx.TestRun.ResultSummary.outcome -cne 'Completed') {
    throw 'Runner did not finish both facts and all required fixtures.'
}
Write-Host "Reconciled $($results.Count) passing tests against $pin. Fully observed = $($record.FullyObserved)."
