# Fresh representative parity cohort, not a reconstruction of the earlier 23 fixtures.
# Pin both cells to the same reader and format projects; vary only the shared test framework.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Fat','SquashFs','Xfs','Lvm','Udf','ExFat','Btrfs','Iso9660','Partitions')][string] $Project,
    [Parameter(Mandatory)][string] $Format,
    [Parameter(Mandatory)][string] $ObserverSha,
    [Parameter(Mandatory)][string] $DatasetRoot,
    [Parameter(Mandatory)][string] $DatasetRevision,
    [Parameter(Mandatory)][string] $Reports
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Invoke-Checked {
    param([string] $Command, [string[]] $Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command exited with $LASTEXITCODE." }
}
function Assert-Equal {
    param($Actual, $Expected, [string] $Message)
    if ($Actual -cne $Expected) { throw "$Message (expected '$Expected', got '$Actual')." }
}
function Sort-Ordinal {
    param([string[]] $Values)
    [Array]::Sort($Values, [StringComparer]::Ordinal)
    return ,$Values
}

Assert-Equal $Format $Project.ToLowerInvariant() 'Project/format'
$source = (Invoke-Checked git @('rev-parse', '--show-toplevel')).Trim()
$reader = (Invoke-Checked git @('rev-parse', 'HEAD')).Trim()
$DatasetRoot = (Resolve-Path -LiteralPath $DatasetRoot).Path
Assert-Equal (Invoke-Checked git @('-C', $DatasetRoot, 'rev-parse', 'HEAD')).Trim() $DatasetRevision 'Dataset revision'
Assert-Equal (Invoke-Checked git @('-C', $source, 'rev-parse', "$ObserverSha^{commit}")).Trim() $ObserverSha 'Observer revision'
$Reports = [IO.Path]::GetFullPath($Reports)
if (Test-Path -LiteralPath $Reports) { throw "Report directory already exists: $Reports" }
New-Item -ItemType Directory -Path $Reports | Out-Null

# Pick three small, distinct fixtures with declared cases: first all-valid, first
# adverse, then another smallest distinct fixture. Evidence is derived from Git,
# not the assets that happen to be present. Size ordering limits CI resources.
$manifestRoot = Join-Path $DatasetRoot "images/$Format"
$catalog = @(foreach ($path in (Invoke-Checked git @('-C', $DatasetRoot, 'ls-tree', '-r', '--name-only', $DatasetRevision, "--", "images/$Format"))) {
    if ($path -cnotmatch '^images/[^/]+/([a-zA-Z0-9_-]+)\.manifest\.json$') { continue }
    $name = $Matches[1]
    $file = Join-Path $DatasetRoot $path
    $blob = (Invoke-Checked git @('-C', $DatasetRoot, 'rev-parse', "${DatasetRevision}:$path")).Trim()
    Assert-Equal (Invoke-Checked git @('-C', $DatasetRoot, 'hash-object', $file)).Trim() $blob "Manifest $name"
    $m = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json
    Assert-Equal $m.fixture $name 'Manifest owner'
    if ($null -eq $m.expect.PSObject.Properties['cases']) { continue }
    $cases = @($m.expect.cases | Where-Object { $_ -ne $null })
    if ($cases.Count -eq 0) { continue }
    [pscustomobject]@{
        Name = $name; Manifest = (Get-FileHash -LiteralPath $file).Hash
        Cases = @($cases | ForEach-Object { $_.id })
        AllValid = ($m.expect.PSObject.Properties['open'] -and $m.expect.open -ceq 'ok' -and @($cases | Where-Object { $_.result -cne 'reads-as-valid' }).Count -eq 0)
        Bytes = ($m.images | ForEach-Object { [long] $_.bytes } | Measure-Object -Sum).Sum
    }
})
$ordered = @($catalog | Sort-Object Bytes, Name)
$valid = $ordered | Where-Object AllValid | Select-Object -First 1
$adverse = $ordered | Where-Object { -not $_.AllValid } | Select-Object -First 1
if ($null -eq $valid -or $null -eq $adverse) { throw "Missing valid/adverse cohort for $Format" }
$third = $ordered | Where-Object { $_.Name -cnotin @($valid.Name, $adverse.Name) } | Select-Object -First 1
if ($null -eq $third) { throw "Insufficient cohort for $Format" }
$selected = @($valid, $adverse, $third)
$names = Sort-Ordinal ([string[]] @($selected | ForEach-Object Name))
$inventory = Join-Path $Reports 'inventory.jsonl'
$inventoryRows = foreach ($name in $names) {
    $row = $selected | Where-Object Name -CEQ $name
    [ordered]@{ Format = $Format; Name = $name; Manifest = $row.Manifest; Cases = $row.Cases } | ConvertTo-Json -Compress
}
$inventoryRows | Set-Content -LiteralPath $inventory -Encoding utf8NoBOM
$inventoryHash = (Get-FileHash -LiteralPath $inventory).Hash
[ordered]@{ Reader = $reader; OriginalShared = $ObserverSha; ReconciledShared = $reader
    Dataset = $DatasetRevision; Format = $Format; InventoryHash = $inventoryHash; Fixtures = $names
    CatalogWithCases = $catalog.Count; Selection = 'fresh representative, size ordered, valid/adverse/third' } |
    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Reports 'plan.json') -Encoding utf8NoBOM
Invoke-Checked python @((Join-Path $DatasetRoot 'tools/corpus/common/fetch.py'), $Format,
    '--manifests', $manifestRoot, '--to', $manifestRoot, '--only', ($names -join ','))

$temporary = [IO.Directory]::CreateTempSubdirectory('discutils-non-ext-').FullName
$worktrees = [Collections.Generic.List[string]]::new()
$prefix = "DISCUTILS_CORPUS_$($Format.ToUpperInvariant())"
$env:DISCUTILS_CORPUS_BASELINE = $null
$env:DISCUTILS_CORPUS_INPROCESS = $null
$env:DISCUTILS_CORPUS_ONLY = $names -join ';'
[Environment]::SetEnvironmentVariable($prefix, $manifestRoot)
[Environment]::SetEnvironmentVariable("${prefix}_ONLY", ($names -join ';'))
[Environment]::SetEnvironmentVariable("${prefix}_REQUIRED", '1')
[Environment]::SetEnvironmentVariable("${prefix}_INVENTORY", $inventory)
[Environment]::SetEnvironmentVariable("${prefix}_INVENTORY_SHA256", $inventoryHash)
$env:DISCUTILS_CORPUS_REVISION = $DatasetRevision
$env:DISCUTILS_CORPUS_READER_REVISION = $reader
$env:DISCUTILS_CORPUS_DIAGNOSTICS = '1'

function Invoke-Cell {
    param([string] $Name, [bool] $Original)
    $worktree = Join-Path $temporary $Name
    Invoke-Checked git @('-C', $source, 'worktree', 'add', '--detach', $worktree, $reader) | Out-Host
    $worktrees.Add($worktree)
    if ($Original) {
        Remove-Item -LiteralPath (Join-Path $worktree 'Tests/CorpusTests') -Recurse -Force
        $archive = Join-Path $temporary 'shared.tar'
        Invoke-Checked git @('-C', $source, 'archive', "--output=$archive", $ObserverSha, 'Tests/CorpusTests')
        Invoke-Checked tar @('-xf', $archive, '-C', $worktree)
        # Keep the effective target matrix identical. The older conditional
        # TargetFrameworks expression does not resolve correctly in the current
        # build system; this is build plumbing, not observer behavior.
        Copy-Item -LiteralPath (Join-Path $source 'Tests/CorpusTests/CorpusTests.Format.props') -Destination (Join-Path $worktree 'Tests/CorpusTests/CorpusTests.Format.props') -Force
    }
    # The original framework predates comparison-mode identity/completion reports.
    # It runs with the same explicit roster and reports even if a fixture differs
    # from its tracked known-failure list. Reference-validation facts must pass.
    $env:DISCUTILS_CORPUS_COMPARISON = if ($Original) { $null } else { '1' }
    $env:DISCUTILS_CORPUS_OBSERVER_REVISION = if ($Original) { $ObserverSha } else { $reader }
    $env:DISCUTILS_CORPUS_REPORT = Join-Path $Reports $Name
    $trx = Join-Path $Reports "$Name-trx"
    & dotnet test (Join-Path $worktree "Tests/CorpusTests.$Project/CorpusTests.$Project.csproj") -c Release -f net10.0 --logger 'trx;LogFileName=run.trx' --results-directory $trx | Out-Host
    $exitCode = $LASTEXITCODE
    $trxPath = Join-Path $trx 'run.trx'
    if (!(Test-Path -LiteralPath $trxPath)) { throw "$Name failed before producing test evidence (dotnet test exit $exitCode)" }
    [xml] $report = Get-Content -Raw -LiteralPath $trxPath
    $tests = @($report.SelectNodes("//*[local-name()='UnitTestResult']"))
    $observed = @(foreach ($test in $tests) {
        if ($test.testName -match '\.Fixture\(fixture: "([^"]+)"\)$') {
            if ($test.outcome -notin @('Passed','Failed')) { throw "$Name skipped fixture $($test.testName)" }
            if (-not $Original -and $test.outcome -ne 'Passed') { throw "$Name failed fixture $($test.testName)" }
            $Matches[1]
        } elseif ($test.outcome -ne 'Passed') { throw "$Name failed reference fact $($test.testName)" }
    })
    Assert-Equal ((Sort-Ordinal ([string[]] $observed)) -join ';') ($names -join ';') "$Name executed roster"
    Assert-Equal $tests.Count ($names.Count + $(if ($Format -eq 'partitions') { 3 } else { 2 })) "$Name test count"
    if ($exitCode -ne 0 -and (!$Original -or @($tests | Where-Object outcome -EQ 'Failed').Count -eq 0)) { throw "$Name dotnet test exit $exitCode" }
    $folder = Join-Path $env:DISCUTILS_CORPUS_REPORT "$Format/net10.0"
    $results = Join-Path $folder 'results.tsv'
    $rows = @(Get-Content -LiteralPath $results | Select-Object -Skip 1)
    $expected = Sort-Ordinal ([string[]] @(foreach ($row in $selected) { foreach ($case in $row.Cases) { "$($row.Name)/$case" } }))
    $actual = Sort-Ordinal ([string[]] @(foreach ($row in $rows) {
        $parts = $row.Split([char]9)
        Assert-Equal $parts.Count 8 "$Name verdict columns"
        if ($parts[1] -ne '-') { "$($parts[0])/$($parts[1])" }
    }))
    Assert-Equal ($actual -join ';') ($expected -join ';') "$Name declared case coverage"
    if (!$Original) {
        $identity = Get-Content -Raw -LiteralPath (Join-Path $folder 'identity.json') | ConvertFrom-Json
        $complete = Get-Content -Raw -LiteralPath (Join-Path $folder 'completion.json') | ConvertFrom-Json
        Assert-Equal $identity.ReaderRevision $reader "$Name reader"
        Assert-Equal $identity.ObserverRevision $reader "$Name observer"
        Assert-Equal $identity.DatasetRevision $DatasetRevision "$Name dataset"
        Assert-Equal $identity.InventoryHash $inventoryHash "$Name inventory"
        Assert-Equal $complete.ResultsHash (Get-FileHash -LiteralPath $results).Hash "$Name results"
        Assert-Equal $complete.PublicationEnabled $false "$Name publication"
    }
    [pscustomobject]@{ Folder = $folder; Rows = $rows; ExitCode = $exitCode }
}
try {
    $a = Invoke-Cell 'a-original' $true
    $b = Invoke-Cell 'b-reconciled' $false
    # Compare exact sorted rows, preserving multiplicity. For empty difference files,
    # use an empty array instead of passing a null object to Compare-Object.
    $before = Sort-Ordinal ([string[]] $a.Rows)
    $after = Sort-Ordinal ([string[]] $b.Rows)
    $differences = @(if (($before -join [char]10) -cne ($after -join [char]10)) {
        [pscustomobject]@{ Original = $before; Reconciled = $after }
    })
    $fields = @(foreach ($name in $names) {
        $oldPath = Join-Path $a.Folder "differences/$name.tsv"
        $newPath = Join-Path $b.Folder "differences/$name.tsv"
        $oldRows = Sort-Ordinal ([string[]] @(if (Test-Path -LiteralPath $oldPath) { Get-Content -LiteralPath $oldPath }))
        $newRows = Sort-Ordinal ([string[]] @(if (Test-Path -LiteralPath $newPath) { Get-Content -LiteralPath $newPath }))
        if (($oldRows -join [char]10) -cne ($newRows -join [char]10)) {
            [pscustomobject]@{ Fixture = $name; Original = $oldRows; Reconciled = $newRows }
        }
        if ($oldRows.Count -ge 10000 -or $newRows.Count -ge 10000) {
            throw "$name reached the original difference-report limit; cannot establish field parity"
        }
    })
    [ordered]@{ Format = $Format; Fixtures = $names; OriginalExit = $a.ExitCode; ReconciledExit = $b.ExitCode
        VerdictDifferences = $differences; FieldDifferences = $fields; Identical = ($differences.Count -eq 0 -and $fields.Count -eq 0) } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Reports 'parity.json') -Encoding utf8NoBOM
    if ($differences.Count -ne 0 -or $fields.Count -ne 0) { throw "Parity differences for $Format; inspect artifact." }
} finally {
    foreach ($worktree in $worktrees) {
        Invoke-Checked git @('-C', $source, 'worktree', 'remove', '--force', $worktree) | Out-Host
    }
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
