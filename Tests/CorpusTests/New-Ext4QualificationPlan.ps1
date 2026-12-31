# Freeze the entire tracked Ext4 catalog before any payload fetch, and partition it
# into deterministic, disjoint batches for the hosted qualification runners.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DatasetRoot,
    [Parameter(Mandatory)][string] $DatasetRevision,
    [Parameter(Mandatory)][string] $BaseSha,
    [Parameter(Mandatory)][string] $ObserverSha,
    [Parameter(Mandatory)][string] $Reports,
    [int] $ExpectedFixtures = 593,
    [int] $Shards = 20
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Git {
    param([string] $Root, [string[]] $Arguments)
    & git -C $Root @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git exited with $LASTEXITCODE." }
}

$source = (Invoke-Git . @('rev-parse', '--show-toplevel')).Trim()
$candidate = (Invoke-Git $source @('rev-parse', 'HEAD')).Trim()
$DatasetRoot = (Resolve-Path -LiteralPath $DatasetRoot).Path
foreach ($sha in @($DatasetRevision, $BaseSha, $ObserverSha, $candidate)) {
    if ($sha -cnotmatch '^[0-9a-f]{40}$') { throw "Expected a full commit SHA: $sha" }
}
if ((Invoke-Git $DatasetRoot @('rev-parse', 'HEAD')).Trim() -cne $DatasetRevision) {
    throw 'Dataset checkout differs from the pinned revision.'
}
if ($ExpectedFixtures -lt 1 -or $Shards -lt 1 -or $Shards -gt $ExpectedFixtures) {
    throw 'Invalid inventory count or shard count.'
}
$paths = [string[]] @(Invoke-Git $DatasetRoot @('ls-tree', '-r', '--name-only', $DatasetRevision, '--', 'images/ext4') |
    Where-Object { $_ -clike '*.manifest.json' })
[Array]::Sort($paths, [StringComparer]::Ordinal)
if ($paths.Count -ne $ExpectedFixtures) {
    throw "Pinned catalog contains $($paths.Count) manifests, expected $ExpectedFixtures; review the catalog before changing the lock."
}
$roster = foreach ($relative in $paths) {
    if ($relative -cnotmatch '^images/ext4/(ext[234]-[a-z0-9-]+)\.manifest\.json$') {
        throw "Unexpected manifest path $relative"
    }
    $name = $Matches[1]
    $path = Join-Path $DatasetRoot $relative
    $blob = (Invoke-Git $DatasetRoot @('rev-parse', "$DatasetRevision`:$relative")).Trim()
    if ((Invoke-Git $DatasetRoot @('hash-object', $path)).Trim() -cne $blob) { throw "Manifest drift: $name" }
    $manifest = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    if ($manifest.fixture -cne $name) { throw "Manifest owner differs: $name" }
    $caseIds = @($manifest.expect.cases | ForEach-Object { $_.id })
    if (@($caseIds | Select-Object -Unique).Count -ne $caseIds.Count) { throw "Duplicate case IDs: $name" }
    [pscustomobject]@{
        Format = 'ext4'; Name = $name; Manifest = (Get-FileHash -LiteralPath $path).Hash
        Cases = $caseIds; ListingBytes = [long] $manifest.views[0].bytes
    }
}
$Reports = [IO.Path]::GetFullPath($Reports)
if (Test-Path -LiteralPath $Reports) { throw "Report directory already exists: $Reports" }
New-Item -ItemType Directory -Path $Reports | Out-Null
$inventory = Join-Path $Reports 'inventory.jsonl'
$roster | ForEach-Object {
    [ordered]@{ Format = $_.Format; Name = $_.Name; Manifest = $_.Manifest; Cases = $_.Cases } | ConvertTo-Json -Compress
} | Set-Content -LiteralPath $inventory -Encoding utf8NoBOM

# Round-robin deal by descending listing size, so the largest listings are spread
# across runners instead of placing all neighboring large fixtures together.
$ordered = @($roster | Sort-Object -Property @{Expression='ListingBytes';Descending=$true}, Name)
$matrix = @(for ($i = 0; $i -lt $Shards; $i++) {
    $names = [string[]] @(for ($j = $i; $j -lt $ordered.Count; $j += $Shards) { $ordered[$j].Name })
    [Array]::Sort($names, [StringComparer]::Ordinal)
    [ordered]@{ shard = ('{0:d2}' -f ($i + 1)); fixtures = ($names -join ',') }
})
[ordered]@{
    DatasetRevision = $DatasetRevision; BaseSha = $BaseSha; CandidateSha = $candidate
    ObserverSha = $ObserverSha; ExpectedFixtures = $ExpectedFixtures
    DeclaredCases = ($roster | ForEach-Object { $_.Cases.Count } | Measure-Object -Sum).Sum
    InventoryHash = (Get-FileHash -LiteralPath $inventory).Hash
    Shards = $matrix
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Reports 'plan.json') -Encoding utf8NoBOM
$matrixJson = @{ include = $matrix } | ConvertTo-Json -Compress -Depth 5
if ($env:GITHUB_OUTPUT) { "matrix=$matrixJson" | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8 }
Write-Host "Pinned $ExpectedFixtures manifests in $Shards disjoint batches; declared cases: $(($roster | ForEach-Object { $_.Cases.Count } | Measure-Object -Sum).Sum)."
