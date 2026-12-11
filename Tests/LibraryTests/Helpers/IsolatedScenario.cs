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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace LibraryTests.Helpers;

/// <summary>
/// A deterministic scenario that a test can run in a child process of its own.
/// </summary>
/// <param name="Name">Unique name within its group, also used to select the scenario in a child process.</param>
/// <param name="Expected">Summary the scenario must return when it completes successfully.</param>
/// <param name="Run">Runs the scenario, asserting its intermediate results, and returns its summary.</param>
/// <param name="MayTerminateProcess">
/// Whether a regression could terminate the process running the scenario, for example by unbounded
/// recursion. Such a scenario must only run in a child process.
/// </param>
public sealed record IsolatedScenario(string Name, string Expected, Func<Task<string>> Run, bool MayTerminateProcess);

/// <summary>
/// A named group of <see cref="IsolatedScenario"/> instances and the implementation assembly they exercise.
/// </summary>
public sealed class IsolatedScenarioGroup
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IsolatedScenarioGroup"/> class.
    /// </summary>
    /// <param name="name">The group name, used to select the group in a child process.</param>
    /// <param name="implementation">
    /// The assembly under test. A child process reports the module version ID of the copy it loaded,
    /// so that the test can verify that the child exercised the same build as the test process.
    /// </param>
    /// <param name="scenarios">The scenarios, with unique names.</param>
    public IsolatedScenarioGroup(string name, Assembly implementation, IEnumerable<IsolatedScenario> scenarios)
    {
        Name = name;
        Implementation = implementation;
        Scenarios = scenarios.ToDictionary(s => s.Name, StringComparer.Ordinal);
    }

    /// <summary>Gets the group name.</summary>
    public string Name { get; }

    /// <summary>Gets the assembly under test.</summary>
    public Assembly Implementation { get; }

    /// <summary>Gets the scenarios by name.</summary>
    public IReadOnlyDictionary<string, IsolatedScenario> Scenarios { get; }

    /// <summary>
    /// Gets the names of the scenarios accepted by <paramref name="filter"/>, in ordinal order, for theory data.
    /// </summary>
    /// <param name="filter">Selects scenarios, or <see langword="null"/> for all scenarios.</param>
    public TheoryData<string> GetNames(Func<IsolatedScenario, bool>? filter = null)
    {
        var data = new TheoryData<string>();
        foreach (var scenario in Scenarios.Values
            .Where(s => filter is null || filter(s))
            .OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            data.Add(scenario.Name);
        }

        return data;
    }
}
