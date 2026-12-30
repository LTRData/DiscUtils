# Run the three-cell Ext4 qualification comparison on a clean checkout.
# The two reference-observer cells differ only in reader source revision.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $BaseSha,
    [Parameter(Mandatory)][string] $ObserverSha,
    [Parameter(Mandatory)][string] $DatasetRoot,
    [Parameter(Mandatory)][string] $DatasetRevision,
    [Parameter(Mandatory)][string[]] $Fixtures,
    [Parameter(Mandatory)][string] $Reports,
    [ValidateSet('net10.0', 'net11.0')][string] $Framework = 'net10.0'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Checked {
    param([string] $Command, [string[]] $Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command exited with $LASTEXITCODE."
    }
}

function Get-GitRevision {
    param([string] $Root, [string] $Revision)
    (Invoke-Checked git @('-C', $Root, 'rev-parse', '--verify', "$Revision^{commit}")).Trim()
}

function Assert-Equal {
    param($Actual, $Expected, [string] $Message)
    if ($Actual -cne $Expected) {
        throw "$Message (expected '$Expected', got '$Actual')."
    }
}

$source = (Invoke-Checked git @('rev-parse', '--show-toplevel')).Trim()
$candidate = Get-GitRevision $source HEAD
foreach ($sha in @($BaseSha, $ObserverSha, $DatasetRevision)) {
    if ($sha -cnotmatch '^[0-9a-f]{40}$') { throw "Expected a full commit SHA: $sha" }
}
Assert-Equal (Get-GitRevision $source $BaseSha) $BaseSha 'Base revision'
Assert-Equal (Get-GitRevision $source $ObserverSha) $ObserverSha 'Observer revision'
$DatasetRoot = (Resolve-Path -LiteralPath $DatasetRoot).Path
Assert-Equal (Get-GitRevision $DatasetRoot HEAD) $DatasetRevision 'Dataset revision'
$Reports = [IO.Path]::GetFullPath($Reports)
if (Test-Path -LiteralPath $Reports) { throw "Report directory already exists: $Reports" }

# Never take completeness from downloaded files. Pin the selected manifests and case IDs
# from the checked-out catalog, before fetching any payloads.
if ($Fixtures.Count -eq 0 -or @($Fixtures | Where-Object { $_ -cnotmatch '^ext[234]-[a-z0-9-]+$' }).Count -ne 0) {
    throw 'Specify an explicit Ext fixture roster.'
}
$names = [string[]] $Fixtures.Clone()
[Array]::Sort($names, [StringComparer]::Ordinal)
Assert-Equal @($names | Select-Object -Unique).Count $names.Count 'Unique fixture roster'
$manifestRoot = Join-Path $DatasetRoot 'images/ext4'
New-Item -ItemType Directory -Path $Reports | Out-Null
$inventory = Join-Path $Reports 'inventory.jsonl'
$rows = foreach ($name in $names) {
    $relative = "images/ext4/$name.manifest.json"
    $path = Join-Path $DatasetRoot $relative
    $blob = (Invoke-Checked git @('-C', $DatasetRoot, 'rev-parse', "$DatasetRevision`:$relative")).Trim()
    Assert-Equal (Invoke-Checked git @('-C', $DatasetRoot, 'hash-object', $path)).Trim() $blob "Pinned manifest $name"
    $manifest = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    Assert-Equal $manifest.fixture $name 'Manifest owner'
    [ordered]@{
        Format = 'ext4'; Name = $name; Manifest = (Get-FileHash -LiteralPath $path).Hash
        Cases = @($manifest.expect.cases | ForEach-Object { $_.id })
    } | ConvertTo-Json -Compress
}
$rows | Set-Content -LiteralPath $inventory -Encoding utf8NoBOM
$inventoryHash = (Get-FileHash -LiteralPath $inventory).Hash

# Use the fixture repository's existing verified fetcher, not a second downloader.
Invoke-Checked python @((Join-Path $DatasetRoot 'tools/corpus/common/fetch.py'), 'ext4',
    '--manifests', $manifestRoot, '--to', $manifestRoot, '--only', ($names -join ','))

$temporary = [IO.Directory]::CreateTempSubdirectory('discutils-comparison-').FullName
$worktrees = [Collections.Generic.List[string]]::new()
$environment = @{
    DISCUTILS_CORPUS = $null; DISCUTILS_DATASET = $null
    DISCUTILS_CORPUS_ONLY = $null; DISCUTILS_CORPUS_EXT4_IMAGES = $null
    DISCUTILS_CORPUS_BASELINE = $null; DISCUTILS_CORPUS_INPROCESS = $null
    DISCUTILS_CORPUS_COMPARISON = '1'; DISCUTILS_CORPUS_DIAGNOSTICS = '1'
    DISCUTILS_CORPUS_EXT4_REQUIRED = '1'; DISCUTILS_CORPUS_EXT4 = $manifestRoot
    DISCUTILS_CORPUS_EXT4_ONLY = ($names -join ';')
    DISCUTILS_CORPUS_EXT4_INVENTORY = $inventory
    DISCUTILS_CORPUS_EXT4_INVENTORY_SHA256 = $inventoryHash
    DISCUTILS_CORPUS_REVISION = $DatasetRevision
    DISCUTILS_CORPUS_REPORT = $null; DISCUTILS_CORPUS_READER_REVISION = $null
    DISCUTILS_CORPUS_OBSERVER_REVISION = $null
}
$previous = @{}
foreach ($key in $environment.Keys) {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key)
    [Environment]::SetEnvironmentVariable($key, $environment[$key])
}

function Copy-PinnedDirectory {
    param([string] $Worktree, [string] $Revision, [string] $Relative)
    $target = Join-Path $Worktree $Relative
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    $archive = Join-Path $temporary 'source.tar'
    Invoke-Checked git @('-C', $source, 'archive', "--output=$archive", $Revision, $Relative)
    Invoke-Checked tar @('-xf', $archive, '-C', $Worktree)
    Remove-Item -LiteralPath $archive
}

function Invoke-Cell {
    param([string] $Name, [string] $Reader, [bool] $ReferenceObserver)
    $worktree = Join-Path $temporary $Name
    Invoke-Checked git @('-C', $source, 'worktree', 'add', '--detach', $worktree, $Reader) | Out-Host
    $worktrees.Add($worktree)
    if ($ReferenceObserver) {
        Copy-PinnedDirectory $worktree $candidate 'Tests/CorpusTests'
        Copy-PinnedDirectory $worktree $ObserverSha 'Tests/CorpusTests.Ext4'
    }

    $report = Join-Path $Reports $Name
    $env:DISCUTILS_CORPUS_REPORT = $report
    $env:DISCUTILS_CORPUS_READER_REVISION = $Reader
    $env:DISCUTILS_CORPUS_OBSERVER_REVISION = if ($ReferenceObserver) { "$ObserverSha;shared=$candidate" } else { $candidate }
    $trxFolder = Join-Path $Reports "$Name-trx"
    Invoke-Checked dotnet @('test', (Join-Path $worktree 'Tests/CorpusTests.Ext4/CorpusTests.Ext4.csproj'),
        '-c', 'Release', '-f', $Framework, '--filter', 'FullyQualifiedName~CorpusTests.Ext4.Ext4CorpusTest',
        '--logger', 'trx;LogFileName=run.trx', '--results-directory', $trxFolder) | Out-Host

    [xml] $trx = Get-Content -Raw -LiteralPath (Join-Path $trxFolder 'run.trx')
    $tests = @($trx.SelectNodes("//*[local-name()='UnitTestResult']"))
    Assert-Equal $tests.Count ($names.Count + 2) "$Name test count"
    $observed = @(foreach ($test in $tests) {
        Assert-Equal $test.outcome 'Passed' "$Name $($test.testName)"
        if ($test.testName -match '\.Fixture\(fixture: "([^"]+)"\)$') { $Matches[1] }
        elseif ($test.testName -notmatch '\.(SetIsComplete|ListingsPassAsTheirOwnReading)$') {
            throw "Unexpected test $($test.testName)"
        }
    })
    [Array]::Sort($observed, [StringComparer]::Ordinal)
    Assert-Equal ($observed -join ';') ($names -join ';') "$Name executed roster"
    $folder = Join-Path $report "ext4/$Framework"
    $identity = Get-Content -Raw -LiteralPath (Join-Path $folder 'identity.json') | ConvertFrom-Json
    $complete = Get-Content -Raw -LiteralPath (Join-Path $folder 'completion.json') | ConvertFrom-Json
    Assert-Equal $complete.RunId $identity.RunId "$Name completion run"
    Assert-Equal $identity.InventoryHash $inventoryHash "$Name inventory"
    Assert-Equal $complete.InventoryHash $inventoryHash "$Name completion inventory"
    Assert-Equal $identity.CorpusHash $complete.CorpusHash "$Name corpus identity"
    Assert-Equal $identity.BaselineHash $complete.BaselineHash "$Name baseline identity"
    Assert-Equal $identity.ReaderRevision $Reader "$Name reader revision"
    Assert-Equal $identity.ObserverRevision $env:DISCUTILS_CORPUS_OBSERVER_REVISION "$Name observer revision"
    Assert-Equal $identity.DatasetRevision $DatasetRevision "$Name dataset revision"
    Assert-Equal $identity.PublicationEnabled $false "$Name publication"
    Assert-Equal $complete.PublicationEnabled $false "$Name completion publication"
    Assert-Equal ($identity.Fixtures -join ';') ($names -join ';') "$Name identity roster"
    $results = Join-Path $folder 'results.tsv'
    Assert-Equal (Get-FileHash -LiteralPath $results).Hash $complete.ResultsHash "$Name report checksum"

    $cases = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($line in Get-Content -LiteralPath $results | Select-Object -Skip 1) {
        $fields = $line.Split("`t")
        Assert-Equal $fields.Count 8 "$Name verdict columns"
        $cases.Add("$($fields[0])/$($fields[1])", [pscustomobject]@{
            Verdict = $fields[3]; Kinds = $fields[4]; Answer = $fields[5]
        })
    }
    Write-Host "$Name completed: $($complete.VerdictCounts | ConvertTo-Json -Compress); fully observed=$($complete.FullyObserved)"
    [pscustomobject]@{ Identity = $identity; Completion = $complete; Cases = $cases; Folder = $folder }
}

try {
    $a = Invoke-Cell 'a-base-reference' $BaseSha $true
    $b = Invoke-Cell 'b-candidate-reference' $candidate $true
    $e = Invoke-Cell 'e-candidate-native' $candidate $false
    Assert-Equal $a.Identity.CorpusHash $b.Identity.CorpusHash 'A/B corpus'
    Assert-Equal $a.Identity.CorpusHash $e.Identity.CorpusHash 'A/E corpus'
    Assert-Equal $a.Identity.ObserverRevision $b.Identity.ObserverRevision 'A/B observer'
    Assert-Equal $a.Identity.BaselineHash $b.Identity.BaselineHash 'A/B reference baseline'
    $keys = [string[]] @(@($a.Cases.Keys) + @($b.Cases.Keys) | Select-Object -Unique)
    [Array]::Sort($keys, [StringComparer]::Ordinal)
    $changes = foreach ($key in $keys) {
        $before = if ($a.Cases.ContainsKey($key)) { $a.Cases[$key] } else { $null }
        $after = if ($b.Cases.ContainsKey($key)) { $b.Cases[$key] } else { $null }
        $old = if ($null -eq $before) { 'absent' } else { "$($before.Verdict)|$($before.Kinds)|$($before.Answer)" }
        $new = if ($null -eq $after) { 'absent' } else { "$($after.Verdict)|$($after.Kinds)|$($after.Answer)" }
        if ($old -cne $new) { "$key`t$old`t$new" }
    }
    @("# fixture/case`tbase verdict|kinds|answer`tcandidate verdict|kinds|answer") + @($changes) |
        Set-Content -LiteralPath (Join-Path $Reports 'reader-changes.tsv') -Encoding utf8NoBOM
    # Retain exact field-level differences, even when the case verdict and kinds did not change.
    $detail = Join-Path $Reports 'reader-field-changes.tsv'
    "fixture`tchange`tcase`tpath`tfield`twhat" | Set-Content -LiteralPath $detail -Encoding utf8NoBOM
    $resolved = 0
    $added = 0
    foreach ($name in $names) {
        $oldPath = Join-Path $a.Folder "differences/$name.tsv"
        $newPath = Join-Path $b.Folder "differences/$name.tsv"
        $oldRows = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $newRows = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        if (Test-Path -LiteralPath $oldPath) {
            foreach ($line in Get-Content -LiteralPath $oldPath) { [void] $oldRows.Add($line) }
        }
        if (Test-Path -LiteralPath $newPath) {
            foreach ($line in Get-Content -LiteralPath $newPath) { [void] $newRows.Add($line) }
        }
        $oldOnly = [string[]] @($oldRows | Where-Object { -not $newRows.Contains($_) })
        $newOnly = [string[]] @($newRows | Where-Object { -not $oldRows.Contains($_) })
        [Array]::Sort($oldOnly, [StringComparer]::Ordinal)
        [Array]::Sort($newOnly, [StringComparer]::Ordinal)
        $resolved += $oldOnly.Count
        $added += $newOnly.Count
        if ($oldOnly.Count -ne 0) {
            $oldOnly | ForEach-Object { "$name`tremoved`t$_" } | Add-Content -LiteralPath $detail -Encoding utf8NoBOM
        }
        if ($newOnly.Count -ne 0) {
            $newOnly | ForEach-Object { "$name`tadded`t$_" } | Add-Content -LiteralPath $detail -Encoding utf8NoBOM
        }
    }

    Write-Host "A/B changed case rows: $(@($changes | Where-Object { $_ }).Count); field differences removed=$resolved, added=$added. E uses different observation capabilities; review independently."
} finally {
    foreach ($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key])
    }
    foreach ($worktree in $worktrees) {
        Invoke-Checked git @('-C', $source, 'worktree', 'remove', '--force', $worktree) | Out-Host
    }
    Remove-Item -LiteralPath $temporary -Recurse -Force
}
