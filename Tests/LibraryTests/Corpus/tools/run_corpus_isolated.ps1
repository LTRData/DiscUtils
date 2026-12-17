#requires -Version 7.0
# Run each ext4 fixture in its own process. Keep logs, traces and partial reports on interruption.
# Existing completed reports are skipped unless selected with -Only. Use a fresh -Reports for a new baseline.
param(
    [Parameter(Mandatory)] [string]$Reports,
    [Parameter(Mandatory)] [string]$Views,
    [string]$Images,
    [ValidateRange(1, 128)] [int]$Parallel = 6,
    [ValidateRange(0.01, 1440)] [double]$TimeoutMin = 10,
    [string[]]$Only,
    [ValidateSet('net10.0', 'net11.0')] [string]$Framework = 'net10.0'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path
$views = (Resolve-Path -LiteralPath $Views).Path
$images = if ($Images) { (Resolve-Path -LiteralPath $Images).Path } else { $views }
$reports = (New-Item -ItemType Directory -Force $Reports).FullName
$run = (New-Item -ItemType Directory (Join-Path $reports ("_run-" + [guid]::NewGuid()))).FullName

$all = Get-ChildItem -LiteralPath $views -File | Where-Object Name -match '\.view\.jsonl(\.zst)?$' |
    ForEach-Object { $_.Name -replace '\.view\.jsonl(\.zst)?$', '' } | Sort-Object -Unique
$queue = [System.Collections.Generic.Queue[string]]::new()
foreach ($name in $all) {
    $old = Join-Path $reports "$name.tsv"
    if ($Only) {
        if ($name -cnotin $Only) { continue }
    }
    elseif ((Test-Path -LiteralPath $old) -and (Get-Content -LiteralPath $old -Tail 1) -match '^result\t') {
        continue
    }
    $queue.Enqueue($name)
}
foreach ($name in $Only) {
    if ($name -cnotin $all) { throw "No view for $name" }
}
if ($queue.Count -eq 0) { return }

dotnet build "$repo/Tests/LibraryTests/LibraryTests.csproj" -c Debug -f $Framework -v q -nologo
if ($LASTEXITCODE) { throw "Test build failed ($LASTEXITCODE)" }
$dll = Get-Item "$repo/Tests/Debug/$Framework/LibraryTests.dll"

function Complete-Fixture($name, $job, $timedOut) {
    $proc = $job.Proc
    $proc.WaitForExit()
    $log = Join-Path $run "$name.log"
    Set-Content -LiteralPath $log -Value @($job.Output.Result, $job.Errors.Result)
    $report = Join-Path $run "$name.tsv"
    $last = if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report -Tail 1 }
    $complete = $last -match '^result\t/\tdifferences=(\d+) '
    if ($timedOut -or !$complete -or $proc.ExitCode -ne [int]([int]$Matches[1] -gt 0)) {
        $reason = if ($timedOut) { 'process-timeout' } else { 'process-error' }
        $trace = Join-Path $run "$name.txt"
        $step = if (Test-Path -LiteralPath $trace) { (Get-Content -LiteralPath $trace -Raw) -replace '[\r\n\t]', ' ' }
        # Preserve even a truncated final row separately. Never manufacture a completed comparison.
        if (Test-Path -LiteralPath $report) { Move-Item -LiteralPath $report -Destination "$report.partial" }
        "$reason`t/`texit $($proc.ExitCode), last step $step, log $log`tfailure" | Set-Content -LiteralPath $report
    }
    $destination = Join-Path $reports "$name.tsv"
    if (Test-Path -LiteralPath $destination) {
        Move-Item -LiteralPath $destination -Destination (Join-Path $run "$name.previous.tsv")
    }
    Move-Item -LiteralPath $report -Destination $destination
    $proc.Dispose()
}

$running = @{}
$finished = 0
try {
    while ($queue.Count -gt 0 -or $running.Count -gt 0) {
        while ($running.Count -lt $Parallel -and $queue.Count -gt 0) {
            $name = $queue.Dequeue()
            $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
            foreach ($arg in @('test', $dll.FullName, '--filter', 'FullyQualifiedName~Ext4CorpusFixtureTest.FixtureMatchesItsView')) {
                $psi.ArgumentList.Add($arg)
            }
            $psi.UseShellExecute = $false
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.Environment['DISCUTILS_CORPUS_EXT4'] = $views
            $psi.Environment['DISCUTILS_CORPUS_EXT4_IMAGES'] = $images
            $psi.Environment['DISCUTILS_CORPUS_REPORT'] = $run
            $psi.Environment['DISCUTILS_CORPUS_TRACE'] = Join-Path $run "$name.txt"
            $psi.Environment['DISCUTILS_CORPUS_ONLY'] = $name
            $p = [System.Diagnostics.Process]::Start($psi)
            $running[$name] = @{
                Proc = $p
                Started = [Diagnostics.Stopwatch]::StartNew()
                Output = $p.StandardOutput.ReadToEndAsync()
                Errors = $p.StandardError.ReadToEndAsync()
            }
        }
        Start-Sleep -Milliseconds 500
        foreach ($name in @($running.Keys)) {
            $job = $running[$name]
            $timedOut = !$job.Proc.HasExited -and $job.Started.Elapsed.TotalMinutes -gt $TimeoutMin
            if ($timedOut) { $job.Proc.Kill($true) }
            elseif (!$job.Proc.HasExited) { continue }
            Complete-Fixture $name $job $timedOut
            $running.Remove($name)
            $finished++
        }
    }
}
finally {
    foreach ($job in $running.Values) {
        if (!$job.Proc.HasExited) { $job.Proc.Kill($true) }
    }
}
"Completed $finished fixtures. Logs and traces in $run"
