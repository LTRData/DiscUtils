# Runs each ext4 corpus fixture through the DiscUtils test in its own process, a few at a time, so a crash or hang only
# costs that fixture. A fixture whose process dies or times out without a report gets a one-line report saying so.
# -Views is the folder of the views (each <fixture>.view.jsonl, or its seekable-zstd .zst as published); -Images defaults to it.
# Usage: run_corpus_isolated.ps1 -Reports <dir> -Views <dir> [-Images <dir>] [-Parallel 6] [-TimeoutMin 10] [-Only a,b,c]
param([Parameter(Mandatory)] [string]$Reports, [Parameter(Mandatory)] [string]$Views, [string]$Images, [int]$Parallel = 6, [int]$TimeoutMin = 10, [string[]]$Only)

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..\..')).Path
$views = $Views
$images = if ($Images) { $Images } else { $Views }
$traces = Join-Path $Reports '_traces'
New-Item -ItemType Directory -Force $Reports, $traces | Out-Null

$all = Get-ChildItem $views -File | Where-Object Name -match '\.view\.jsonl(\.zst)?$' | ForEach-Object { $_.Name -replace '\.view\.jsonl(\.zst)?$', '' } | Sort-Object -Unique
$todo = if ($Only) { $all | Where-Object { $_ -in $Only } } else { $all | Where-Object { -not (Test-Path (Join-Path $Reports "$_.tsv")) } }

dotnet build "$repo\Tests\LibraryTests\LibraryTests.csproj" -f net10.0 -v q -nologo 2>&1 | Select-String ' error ' | Select-Object -First 5
$dll = Get-Item "$repo\Tests\net10.0\LibraryTests.dll"
if (-not $dll) { throw "LibraryTests.dll not found" }

$running = @{}
$queue = [System.Collections.Generic.Queue[string]]::new([string[]]$todo)
$finished = 0
function Complete-Fixture($name, $proc, $reason) {
    $report = Join-Path $Reports "$name.tsv"
    if (-not (Test-Path $report)) {
        $trace = Join-Path $traces "$name.txt"
        $last = if (Test-Path $trace) { (Get-Content $trace -Raw).Trim() } else { '' }
        "$reason`t/`t: $(if ($reason -eq 'hang') { "over $TimeoutMin minutes" } else { "test process died, exit code $($proc.ExitCode)" }), last step: $last" | Set-Content $report
    }
}
while ($queue.Count -gt 0 -or $running.Count -gt 0) {
    while ($running.Count -lt $Parallel -and $queue.Count -gt 0) {
        $name = $queue.Dequeue()
        $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet', "test `"$($dll.FullName)`" --filter `"FullyQualifiedName~Ext4CorpusFixtureTest.FixtureMatchesItsView`"")
        $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
        $psi.Environment['DISCUTILS_CORPUS_EXT4'] = $views
        $psi.Environment['DISCUTILS_CORPUS_EXT4_IMAGES'] = $images
        $psi.Environment['DISCUTILS_CORPUS_REPORT'] = $Reports
        $psi.Environment['DISCUTILS_CORPUS_TRACE'] = Join-Path $traces "$name.txt"
        $psi.Environment['DISCUTILS_CORPUS_ONLY'] = $name
        $p = [System.Diagnostics.Process]::Start($psi)
        $null = $p.StandardOutput.ReadToEndAsync(); $null = $p.StandardError.ReadToEndAsync()
        $running[$name] = @{ Proc = $p; Started = Get-Date }
    }
    Start-Sleep -Milliseconds 500
    foreach ($name in @($running.Keys)) {
        $r = $running[$name]
        if ($r.Proc.HasExited) { Complete-Fixture $name $r.Proc 'crash' }
        elseif ((Get-Date) - $r.Started -gt [TimeSpan]::FromMinutes($TimeoutMin)) {
            & taskkill /PID $r.Proc.Id /T /F 2>&1 | Out-Null
            Complete-Fixture $name $r.Proc 'hang'
        }
        else { continue }
        $running.Remove($name); $finished++
        if ($finished % 50 -eq 0) { "$finished of $($todo.Count) done" }
    }
}
"done: $finished fixtures"
