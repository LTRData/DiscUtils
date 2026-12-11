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
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Helpers;

/// <summary>
/// Checks how <see cref="ChildProcessRunner"/> supervises a child process: completion, a nonzero exit,
/// invalid arguments and a child that does not exit before the deadline.
/// </summary>
public sealed class ChildProcessRunnerTest
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void CompletesScenario()
    {
        var result = ChildProcessRunner.RunScenario(ChildProcessRunnerScenarios.Group, "complete");
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void ReportsExitCode()
    {
        var result = ChildProcessRunner.Run(
            [Program.ScenarioSwitch, ChildProcessRunnerScenarios.GroupName, "exit-42"],
            ChildProcessRunner.ScenarioTimeout);

        Assert.True(result.Started);
        Assert.False(result.TimedOut);
        Assert.Equal(42, result.ExitCode);
        Assert.Contains("exit code 42", result.Describe());
        Assert.DoesNotContain(Program.CompleteMarker, result.StandardOutput);
    }

    [Fact]
    public void RejectsUnknownScenario()
    {
        var result = ChildProcessRunner.Run(
            [Program.ScenarioSwitch, ChildProcessRunnerScenarios.GroupName, "unknown"],
            ChildProcessRunner.ScenarioTimeout);

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain(Program.BeginMarker, result.StandardOutput);
    }

    /// <summary>
    /// A child that does not exit before the deadline is reported as timed out, its output so far is
    /// collected and the process no longer exists afterwards.
    /// </summary>
    [Fact]
    public void KillsChildAfterDeadline()
    {
        var watch = Stopwatch.StartNew();
        var result = ChildProcessRunner.Run(
            [Program.ScenarioSwitch, ChildProcessRunnerScenarios.GroupName, "hang"],
            ShortTimeout);
        watch.Stop();

        Assert.True(result.Started);
        Assert.True(result.TimedOut, result.Describe());
        Assert.Equal(-1, result.ExitCode);
        Assert.InRange(watch.Elapsed, ShortTimeout, ShortTimeout + TimeSpan.FromSeconds(30));
        Assert.Contains("timeout", result.Describe());

        var pidLine = result.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Single(l => l.StartsWith(ChildProcessRunnerScenarios.PidMarker, StringComparison.Ordinal));
        var pid = int.Parse(pidLine.Substring(ChildProcessRunnerScenarios.PidMarker.Length + 1));

        Assert.False(IsRunning(pid), $"Child process {pid} is still running after the deadline.");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// Scenarios that exercise <see cref="ChildProcessRunner"/> itself.
/// </summary>
public static class ChildProcessRunnerScenarios
{
    /// <summary>The name of the scenario group, see <see cref="Group"/>.</summary>
    public const string GroupName = "child-process-runner";

    /// <summary>Precedes the process ID written by the <c>hang</c> scenario.</summary>
    public const string PidMarker = "CHILD-PID";

    /// <summary>Gets all scenarios.</summary>
    public static IsolatedScenarioGroup Group { get; } = new(
        GroupName,
        typeof(ChildProcessRunnerScenarios).Assembly,
        [
            new("complete", "completed", static () => Task.FromResult("completed"), MayTerminateProcess: false),
            new("exit-42", "never", static () =>
            {
                Environment.Exit(42);
                return Task.FromResult("never");
            }, MayTerminateProcess: true),
            new("hang", "never", static async () =>
            {
                Console.WriteLine($"{PidMarker} {Environment.ProcessId}");
                await Task.Delay(Timeout.Infinite);
                return "never";
            }, MayTerminateProcess: true),
        ]);
}

#endif
