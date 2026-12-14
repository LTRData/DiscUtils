//
// Copyright (c) 2026, LTR Data
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

#if NETCOREAPP

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace LibraryTests.Helpers;

/// <summary>
/// The outcome of a child process run by <see cref="ChildProcessRunner"/>.
/// </summary>
/// <param name="Started">Whether the process started.</param>
/// <param name="TimedOut">Whether the process was killed after the deadline.</param>
/// <param name="ExitCode">The exit code, or -1 when the process did not start or timed out.</param>
/// <param name="StandardOutput">Everything the process wrote to standard output.</param>
/// <param name="StandardError">Everything the process wrote to standard error, or the launch failure.</param>
public sealed record ChildProcessResult(bool Started, bool TimedOut, int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>
    /// Describes the outcome for an assertion message, distinguishing a reported failure from
    /// abnormal termination.
    /// </summary>
    public string Describe()
    {
        var outcome = (Started, TimedOut, ExitCode) switch
        {
            (false, _, _) => "launch failure",
            (_, true, _) => "timeout, killed",
            (_, _, 0) => "exit code 0",
            (_, _, 1) => "exit code 1 (reported failure)",
            (_, _, 127) when !OperatingSystem.IsWindows() => "exit code 127 (the .NET host was not found)",
            (_, _, > 128 and < 160) when !OperatingSystem.IsWindows() => $"exit code {ExitCode} (terminated by signal {ExitCode - 128})",
            (_, _, < 0) when OperatingSystem.IsWindows() => $"exit code 0x{ExitCode:X8} (abnormal termination)",
            _ => $"exit code {ExitCode} (abnormal termination)",
        };

        return $"Outcome: {outcome}{Environment.NewLine}Standard output:{Environment.NewLine}{StandardOutput}{Environment.NewLine}Standard error:{Environment.NewLine}{Truncate(StandardError)}";
    }

    private static string Truncate(string text)
        => text.Length <= 4000 ? text : text.Substring(0, 4000) + "...";
}

/// <summary>
/// Runs the test assembly as a supervised child process, see <see cref="Program.Main"/>.
/// </summary>
/// <remarks>
/// <para>
/// The child uses the same .NET host and the test assembly's own runtime configuration, so it runs
/// the same runtime and loads the same build of the libraries as the test process, which the
/// scenario assertions verify. Startup hooks of the test process are not inherited.
/// </para>
/// <para>
/// A child that terminates abnormally, for example by a stack overflow, only fails the test that
/// started it. Crash dumps are disabled for the child, including core files on Unix-like systems.
/// A child that does not exit before the deadline is killed together with any processes it started.
/// The child also exits by itself shortly after the deadline, in case the test process is terminated
/// while it waits.
/// </para>
/// <para>
/// The .NET host is the one named by <c>DOTNET_HOST_PATH</c>, as set by <c>dotnet test</c>, or else the
/// current process when it is the .NET host, or else <c>dotnet</c> from the search path. A host that
/// selects another runtime fails the runtime assertion of <see cref="RunScenario"/> rather than
/// silently testing something else.
/// </para>
/// </remarks>
public static class ChildProcessRunner
{
    /// <summary>
    /// The deadline for a scenario. A scenario normally completes within a second; the deadline is well
    /// below the hang timeout used by continuous integration, so that a hanging child fails its own test,
    /// and bounds the total time when several scenarios hang.
    /// </summary>
    public static readonly TimeSpan ScenarioTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long to wait for the output pipes to close after the child has exited.</summary>
    private static readonly TimeSpan OutputTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs <paramref name="scenario"/> of <paramref name="group"/> in a child process and asserts that the
    /// child used the same runtime and implementation assembly, started the scenario, completed it with
    /// the expected summary and exited normally.
    /// </summary>
    /// <returns>The child process result, for diagnostic output.</returns>
    public static ChildProcessResult RunScenario(IsolatedScenarioGroup group, string scenario)
    {
        var expected = group.Scenarios[scenario].Expected;
        var result = Run([Program.ScenarioSwitch, group.Name, scenario], ScenarioTimeout);

        Assert.True(result.Started, $"The child process could not be started: {result.StandardError}");
        Assert.False(result.TimedOut, $"The child process timed out.{Environment.NewLine}{result.Describe()}");
        Assert.True(result.ExitCode == 0, $"The child process failed.{Environment.NewLine}{result.Describe()}");

        var lines = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains($"{Program.RuntimeMarker} {Environment.Version}", lines);
        Assert.Contains($"{Program.ModuleMarker} {group.Implementation.ManifestModule.ModuleVersionId}", lines);

        var begin = Array.IndexOf(lines, $"{Program.BeginMarker} {group.Name} {scenario}");
        var complete = Array.IndexOf(lines, $"{Program.CompleteMarker} {group.Name} {scenario} {expected}");
        Assert.True(begin >= 0 && complete > begin, $"The child process did not complete the scenario with the expected summary.{Environment.NewLine}{result.Describe()}");
        Assert.Equal(lines.Length - 1, complete);
        Assert.DoesNotContain(lines, l => l.StartsWith(Program.FailedMarker, StringComparison.Ordinal));

        return result;
    }

    /// <summary>
    /// Runs the test assembly with <paramref name="arguments"/> using the same .NET host, with crash
    /// dumps disabled, and waits at most <paramref name="timeout"/>.
    /// </summary>
    public static ChildProcessResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        => RunAssembly(typeof(Program).Assembly.Location, arguments, timeout);

    /// <summary>Runs a managed executable with the same supervision as the isolated scenarios.</summary>
    internal static ChildProcessResult RunAssembly(string assemblyPath, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrEmpty(host) || !File.Exists(host))
        {
            var current = Environment.ProcessPath;
            host = current is not null
                && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? current
                : "dotnet";
        }

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = host;
        }
        else
        {
            // Disable core files for the child only. The shell replaces itself with the host, so the
            // child process is the host itself.
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("ulimit -c 0 && exec \"$0\" \"$@\"");
            startInfo.ArgumentList.Add(host);
        }

        startInfo.ArgumentList.Add("exec");
        // A utility may allow major-version roll-forward. Exercise the runtime under test.
        startInfo.ArgumentList.Add("--runtimeconfig");
        startInfo.ArgumentList.Add(Path.ChangeExtension(typeof(Program).Assembly.Location, ".runtimeconfig.json"));
        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        startInfo.Environment.Remove("DOTNET_STARTUP_HOOKS");

        using var process = new Process { StartInfo = startInfo };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return new(false, false, -1, string.Empty, ex.ToString());
        }

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        var timedOut = !process.WaitForExit((int)timeout.TotalMilliseconds);
        if (timedOut)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
                when (process.HasExited)
                {
                    // Exited after the deadline.
                }

            process.WaitForExit();
        }

        // A process started by the child could keep the pipes open after the child exits.
        var outputCompleted = Task.WaitAny([Task.WhenAll(output, error)], OutputTimeout) == 0;
        var standardOutput = output.IsCompletedSuccessfully ? output.Result : "<standard output incomplete>";
        var standardError = error.IsCompletedSuccessfully ? error.Result : "<standard error incomplete>";
        if (!outputCompleted)
        {
            standardError += $"{Environment.NewLine}<the output pipes were still open {OutputTimeout.TotalSeconds} s after exit>";
        }

        return new(true, timedOut, timedOut ? -1 : process.ExitCode, standardOutput, standardError);
    }
}

#endif
