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
using System.Threading;
using System.Threading.Tasks;
using LibraryTests.Compression;
using LibraryTests.Fat;
using LibraryTests.Helpers;

namespace LibraryTests;

/// <summary>
/// Entry point of the test assembly. The test platform does not call it. <see cref="ChildProcessRunner"/>
/// runs the test assembly as a child process to run one <see cref="IsolatedScenario"/> in a fresh process,
/// outside the test host and the test framework.
/// </summary>
/// <remarks>
/// The child does nothing before the scenario starts except write the markers below, so that the
/// scenario observes a freshly started process.
/// </remarks>
public static class Program
{
    /// <summary>Selects a scenario by group name and scenario name.</summary>
    public const string ScenarioSwitch = "--isolated-scenario";

    /// <summary>Reports <see cref="Environment.Version"/> of the child.</summary>
    public const string RuntimeMarker = "CHILD-RUNTIME";

    /// <summary>Reports the module version ID of the implementation assembly loaded by the child.</summary>
    public const string ModuleMarker = "CHILD-MODULE";

    /// <summary>Reports that the scenario has started.</summary>
    public const string BeginMarker = "CHILD-BEGIN";

    /// <summary>Reports that the scenario has completed, followed by its summary.</summary>
    public const string CompleteMarker = "CHILD-COMPLETE";

    /// <summary>Reports that the scenario failed, followed by the exception type.</summary>
    public const string FailedMarker = "CHILD-FAILED";

    /// <summary>
    /// The time after which a child exits by itself, somewhat longer than the deadline of the supervising test.
    /// </summary>
    private static readonly TimeSpan WatchdogTimeout = ChildProcessRunner.ScenarioTimeout + TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs a scenario when given a scenario switch; otherwise does nothing.
    /// </summary>
    /// <param name="args"><see cref="ScenarioSwitch"/>, the group name and the scenario name.</param>
    /// <returns>
    /// 0 on success, 1 when the scenario failed, 2 for invalid arguments and 3 when the scenario did not
    /// complete within <see cref="WatchdogTimeout"/>.
    /// </returns>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            return 0;
        }

        if (args.Length >= 4 && args[0] == Corpus.Ext4HoleProbe.Switch)
        {
            return Corpus.Ext4HoleProbe.Run(args);
        }

        if (args.Length != 3
            || args[0] != ScenarioSwitch
            || FindGroup(args[1]) is not { } group
            || !group.Scenarios.TryGetValue(args[2], out var scenario))
        {
            Console.Error.WriteLine($"Usage: {ScenarioSwitch} <group> <scenario>");
            return 2;
        }

        // Exit by itself if the supervising test process is gone and nobody kills this process.
        using var watchdog = new Timer(
            static _ =>
            {
                Console.Error.WriteLine($"{FailedMarker} watchdog: no exit {WatchdogTimeout} after start");
                Environment.Exit(3);
            },
            null,
            WatchdogTimeout,
            Timeout.InfiniteTimeSpan);

        Console.WriteLine($"{RuntimeMarker} {Environment.Version}");
        Console.WriteLine($"{ModuleMarker} {group.Implementation.ManifestModule.ModuleVersionId}");
        Console.WriteLine($"{BeginMarker} {group.Name} {scenario.Name}");

        try
        {
            var summary = await scenario.Run().ConfigureAwait(false);
            Console.WriteLine($"{CompleteMarker} {group.Name} {scenario.Name} {summary}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{FailedMarker} {group.Name} {scenario.Name} {ex.GetType().FullName}");
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    /// <summary>
    /// Finds a scenario group by name. Only the selected group is initialized, so that a child process
    /// does not run the static initialization of unrelated scenarios.
    /// </summary>
    private static IsolatedScenarioGroup? FindGroup(string name) => name switch
    {
        ChildProcessRunnerScenarios.GroupName => ChildProcessRunnerScenarios.Group,
        Ext.DirectoryRecordTest.GroupName => Ext.DirectoryRecordTest.Group,
        Ext.ExtentTreeTest.GroupName => Ext.ExtentTreeTest.Group,
        Ext.IndirectFileReadTest.GroupName => Ext.IndirectFileReadTest.Group,
        SizedDeflateStreamScenarios.GroupName => SizedDeflateStreamScenarios.Group,
        FatEncodingInitializationScenarios.GroupName => FatEncodingInitializationScenarios.Group,
        _ => null,
    };
}

#endif