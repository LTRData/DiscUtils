# Reconcile the full catalog against the evidence of every shard. A successful
# collection is evidence completeness, not an assertion that all verdicts are right.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Artifacts,
    [Parameter(Mandatory)][string] $Reports,
    [ValidateSet('net10.0', 'net11.0')][string] $Framework = 'net10.0'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-Equal {
    param($Actual, $Expected, [string] $Message)
    if ($Actual -cne $Expected) { throw "$Message (expected '$Expected', got '$Actual')." }
}
function Read-Json {
    param([string] $Path)
    Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
}
function Read-Inventory {
    param([string] $Path)
    $map = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($line in Get-Content -LiteralPath $Path) {
        $row = $line | ConvertFrom-Json
        $map.Add($row.Name, $row)
    }
    # Keep the dictionary intact even for a one-fixture shard.
    return ,$map
}
function Sort-Names {
    param([string[]] $Names)
    [Array]::Sort($Names, [StringComparer]::Ordinal)
    return ,$Names
}

$planFolder = Join-Path $Artifacts 'ext4-full-plan'
$plan = Read-Json (Join-Path $planFolder 'plan.json')
$inventoryPath = Join-Path $planFolder 'inventory.jsonl'
Assert-Equal (Get-FileHash -LiteralPath $inventoryPath).Hash $plan.InventoryHash 'Full inventory hash'
$inventory = Read-Inventory $inventoryPath
Assert-Equal $inventory.Count $plan.ExpectedFixtures 'Full inventory fixture count'
Assert-Equal ($inventory.Values | ForEach-Object { $_.Cases.Count } | Measure-Object -Sum).Sum $plan.DeclaredCases 'Full inventory case count'
$allocated = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$shardIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($shard in $plan.Shards) {
    if (-not $shardIds.Add($shard.shard)) { throw "Repeated shard $($shard.shard)" }
    foreach ($name in $shard.fixtures.Split(',')) {
        if (-not $inventory.ContainsKey($name) -or -not $allocated.Add($name)) { throw "Unknown or repeated fixture $name" }
    }
}
Assert-Equal $allocated.Count $inventory.Count 'Planned fixture coverage'

$Reports = [IO.Path]::GetFullPath($Reports)
if (Test-Path -LiteralPath $Reports) { throw "Report directory already exists: $Reports" }
New-Item -ItemType Directory -Path $Reports | Out-Null
$cellNames = @('a-base-reference', 'b-candidate-reference', 'e-candidate-native')
$totals = @{}
foreach ($cell in $cellNames) {
    $totals[$cell] = [ordered]@{
        Fixtures = 0; DeclaredCases = 0; SyntheticCases = 0; Verdicts = [ordered]@{}
        IncompletelyObservedShards = @(); Runtimes = @(); BaselineHashes = @()
    }
}
$errors = [Collections.Generic.List[string]]::new()
$completed = [Collections.Generic.List[string]]::new()
$transitions = [ordered]@{}
$changesPath = Join-Path $Reports 'reader-changes.tsv'
$fieldsPath = Join-Path $Reports 'reader-field-changes.tsv'
"# fixture/case`tbase verdict|kinds|answer`tcandidate verdict|kinds|answer" | Set-Content -LiteralPath $changesPath -Encoding utf8NoBOM
"fixture`tchange`tcase`tpath`tfield`twhat" | Set-Content -LiteralPath $fieldsPath -Encoding utf8NoBOM

foreach ($shard in $plan.Shards) {
    $id = $shard.shard
    try {
        $root = Join-Path $Artifacts "ext4-full-shard-$id"
        $names = Sort-Names ([string[]] $shard.fixtures.Split(','))
        $shardInventoryPath = Join-Path $root 'inventory.jsonl'
        $shardInventoryHash = (Get-FileHash -LiteralPath $shardInventoryPath).Hash
        $shardInventory = Read-Inventory $shardInventoryPath
        Assert-Equal ((Sort-Names ([string[]] @($shardInventory.Keys))) -join ',') ($names -join ',') "Shard $id roster"
        $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($name in $names) {
            $a = $inventory[$name]
            $b = $shardInventory[$name]
            Assert-Equal $b.Format $a.Format "$name format"
            Assert-Equal $b.Manifest $a.Manifest "$name manifest"
            Assert-Equal ($b.Cases -join '`n') ($a.Cases -join '`n') "$name case roster"
            foreach ($case in $a.Cases) { [void] $expected.Add("$name`t$case") }
        }
        $validated = @{}
        $corpusHash = $null
        $referenceBaseline = $null
        foreach ($cell in $cellNames) {
            $folder = Join-Path $root "$cell/ext4/$Framework"
            $identity = Read-Json (Join-Path $folder 'identity.json')
            $completion = Read-Json (Join-Path $folder 'completion.json')
            $reader = if ($cell -eq 'a-base-reference') { $plan.BaseSha } else { $plan.CandidateSha }
            $observer = if ($cell -eq 'e-candidate-native') { $plan.CandidateSha } else { "$($plan.ObserverSha);shared=$($plan.CandidateSha)" }
            Assert-Equal $identity.ReaderRevision $reader "$id/$cell reader"
            Assert-Equal $identity.ObserverRevision $observer "$id/$cell observer"
            Assert-Equal $identity.DatasetRevision $plan.DatasetRevision "$id/$cell dataset"
            Assert-Equal $identity.InventoryHash $shardInventoryHash "$id/$cell inventory"
            Assert-Equal $completion.InventoryHash $shardInventoryHash "$id/$cell completion inventory"
            Assert-Equal $completion.RunId $identity.RunId "$id/$cell run"
            Assert-Equal $completion.CorpusHash $identity.CorpusHash "$id/$cell corpus hash"
            Assert-Equal $completion.BaselineHash $identity.BaselineHash "$id/$cell baseline hash"
            Assert-Equal $identity.PublicationEnabled $false "$id/$cell publication"
            Assert-Equal $completion.PublicationEnabled $false "$id/$cell completion publication"
            Assert-Equal ($identity.Fixtures -join ',') ($names -join ',') "$id/$cell identity roster"
            Assert-Equal ((Sort-Names ([string[]] @($completion.Fixtures | ForEach-Object { $_.Name }))) -join ',') ($names -join ',') "$id/$cell completion roster"
            if ($null -eq $corpusHash) { $corpusHash = $identity.CorpusHash }
            Assert-Equal $identity.CorpusHash $corpusHash "$id shared corpus"
            if ($cell -eq 'a-base-reference') { $referenceBaseline = $identity.BaselineHash }
            if ($cell -eq 'b-candidate-reference') { Assert-Equal $identity.BaselineHash $referenceBaseline "$id reference baseline" }

            $results = Join-Path $folder 'results.tsv'
            Assert-Equal (Get-FileHash -LiteralPath $results).Hash $completion.ResultsHash "$id/$cell results hash"
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            $declared = 0
            $synthetic = 0
            $counts = @{}
            $fixtureCounts = @{}
            foreach ($line in Get-Content -LiteralPath $results | Select-Object -Skip 1) {
                $parts = $line.Split("`t")
                Assert-Equal $parts.Count 8 "$id/$cell results columns"
                $name = $parts[0]
                $case = $parts[1]
                $key = "$name`t$case"
                if (-not $shardInventory.ContainsKey($name) -or -not $seen.Add($key)) { throw "$id/$cell invalid or repeated row $key" }
                if ($case -eq '-') { $synthetic++ }
                elseif ($expected.Contains($key)) { $declared++ }
                else { throw "$id/$cell undeclared case $key" }
                $kind = $parts[3]
                $counts[$kind] = 1 + ($counts[$kind] ?? 0)
                $fixtureCounts[$name] = 1 + ($fixtureCounts[$name] ?? 0)
            }
            Assert-Equal $declared $expected.Count "$id/$cell declared case coverage"
            foreach ($fixture in $completion.Fixtures) {
                Assert-Equal ($fixtureCounts[$fixture.Name] ?? 0) $fixture.Cases "$id/$cell fixture rows"
            }
            foreach ($v in $completion.VerdictCounts.PSObject.Properties) {
                Assert-Equal ($counts[$v.Name] ?? 0) $v.Value "$id/$cell verdict count"
            }
            Assert-Equal $counts.Count @($completion.VerdictCounts.PSObject.Properties).Count "$id/$cell verdict kinds"
            $validated[$cell] = @{ Identity = $identity; Completion = $completion; Counts = $counts; Declared = $declared; Synthetic = $synthetic }
        }
        $caseChanges = @(Get-Content -LiteralPath (Join-Path $root 'reader-changes.tsv') | Select-Object -Skip 1)
        $fieldChanges = @(Get-Content -LiteralPath (Join-Path $root 'reader-field-changes.tsv') | Select-Object -Skip 1)
        foreach ($cell in $cellNames) {
            $v = $validated[$cell]
            $t = $totals[$cell]
            $t.Fixtures += $names.Count
            $t.DeclaredCases += $v.Declared
            $t.SyntheticCases += $v.Synthetic
            if (-not $v.Completion.FullyObserved) { $t.IncompletelyObservedShards += $id }
            if ($v.Identity.FrameworkDescription -cnotin $t.Runtimes) { $t.Runtimes += $v.Identity.FrameworkDescription }
            if ($v.Identity.BaselineHash -cnotin $t.BaselineHashes) { $t.BaselineHashes += $v.Identity.BaselineHash }
            foreach ($kind in $v.Counts.Keys) { $t.Verdicts[$kind] = ($t.Verdicts[$kind] ?? 0) + $v.Counts[$kind] }
        }
        foreach ($line in $caseChanges) {
            $parts = $line.Split("`t")
            $transition = "$($parts[1].Split('|')[0]) -> $($parts[2].Split('|')[0])"
            $transitions[$transition] = ($transitions[$transition] ?? 0) + 1
        }
        if ($caseChanges.Count -ne 0) { $caseChanges | Add-Content -LiteralPath $changesPath -Encoding utf8NoBOM }
        if ($fieldChanges.Count -ne 0) { $fieldChanges | Add-Content -LiteralPath $fieldsPath -Encoding utf8NoBOM }
        $completed.Add($id)
        Write-Host "Validated shard $id ($($names.Count) fixtures, $($expected.Count) declared cases)."
    } catch {
        $errors.Add("Shard $id`: $($_.Exception.Message)")
        Write-Warning $errors[$errors.Count - 1]
    }
}
foreach ($cell in $cellNames) {
    $t = $totals[$cell]
    if ($t.Fixtures -ne $plan.ExpectedFixtures -or $t.DeclaredCases -ne $plan.DeclaredCases -or $t.Runtimes.Count -ne 1 -or $t.BaselineHashes.Count -ne 1) {
        $errors.Add("$cell`: incomplete coverage or mixed runtime/baseline identities.")
    }
}
$result = [ordered]@{
    DatasetRevision = $plan.DatasetRevision; BaseSha = $plan.BaseSha; CandidateSha = $plan.CandidateSha
    ObserverSha = $plan.ObserverSha; InventoryHash = $plan.InventoryHash; ExpectedFixtures = $plan.ExpectedFixtures
    DeclaredCases = $plan.DeclaredCases; CompletedShards = $completed; PlannedShards = @($plan.Shards).Count
    EvidenceComplete = ($errors.Count -eq 0); PublicationEnabled = $false
    Cells = $totals; Transitions = $transitions; Errors = $errors
}
$result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Reports 'full-summary.json') -Encoding utf8NoBOM
$result | ConvertTo-Json -Depth 10
if ($errors.Count -ne 0) { throw 'Full corpus evidence is incomplete; inspect summary and per-shard artifacts.' }
