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
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Fat;
using LibraryTests.Helpers;
using Xunit.Abstractions;

namespace LibraryTests.Fat;

public sealed class FatEncodingInitializationTest(ITestOutputHelper output)
{
    /// <summary>Gets the names of all scenarios.</summary>
    public static TheoryData<string> Scenarios => FatEncodingInitializationScenarios.Group.GetNames();

    /// <summary>
    /// Runs each first access in a fresh process. The test framework registers the code-page encoding
    /// provider in the test process, which would hide a missing registration in the library.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public void DefaultEncodingIsAvailableInFreshProcess(string firstAccess)
    {
        var result = ChildProcessRunner.RunScenario(FatEncodingInitializationScenarios.Group, firstAccess);
        output.WriteLine(result.StandardOutput);
    }
}

/// <summary>
/// Scenarios for the first use of the default FAT file name encoding, <see cref="FastEncodingTable.Default"/>,
/// in a process that has not registered the code-page encoding provider.
/// </summary>
/// <remarks>
/// Each scenario requires that code page 437 is not available when it starts, so that it exercises cold
/// initialization, and then checks the default table and an independent single-byte encoding.
/// </remarks>
public static class FatEncodingInitializationScenarios
{
    /// <summary>The name of the scenario group, see <see cref="Group"/>.</summary>
    public const string GroupName = "fat-encoding";

    /// <summary>Gets all scenarios.</summary>
    public static IsolatedScenarioGroup Group { get; } = new(
        GroupName,
        typeof(FastEncodingTable).Assembly,
        [
            Create("direct", static () => { }),
            Create("filesystem", static () =>
            {
                using var disk = new MemoryStream();
                using var filesystem = FatFileSystem.FormatFloppy(disk, FloppyDiskType.DoubleDensity, "ENCODING");
                Assert.Same(FastEncodingTable.Default, filesystem.FatOptions.FileNameEncodingTable);
            }),
            Create("registered", static () =>
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Assert.True(IsCodePage437Available());
            }),
        ]);

    /// <summary>
    /// Creates a scenario that performs <paramref name="firstAccess"/> before checking the default table.
    /// </summary>
    private static IsolatedScenario Create(string name, Action firstAccess)
        => new(
            name,
            $"initially-available=False first-access={name} code-page=437",
            () => Task.FromResult(Run(name, firstAccess)),
            MayTerminateProcess: false);

    private static string Run(string name, Action firstAccess)
    {
        var initiallyAvailable = IsCodePage437Available();
        firstAccess();

        var defaultTable = FastEncodingTable.Default;
        Assert.Equal(437, defaultTable.Encoding.CodePage);
        Assert.Equal(437, Encoding.GetEncoding(437).CodePage);
        Assert.Equal('A', defaultTable.GetCharFromByte(0x41));
        AssertMapping(defaultTable, 0x82, 'é', 0x90);

        var options = new FatFileSystemOptions { FileNameEncoding = Encoding.Latin1 };
        Assert.Same(Encoding.Latin1, options.FileNameEncoding);
        AssertMapping(options.FileNameEncodingTable, 0xe9, 'é', 0xc9);

        Assert.Same(defaultTable, FastEncodingTable.Default);
        AssertMapping(FastEncodingTable.Default, 0x82, 'é', 0x90);

        return $"initially-available={initiallyAvailable} first-access={name} code-page={defaultTable.Encoding.CodePage}";
    }

    private static bool IsCodePage437Available()
    {
        try
        {
            return Encoding.GetEncoding(437).CodePage == 437;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static void AssertMapping(FastEncodingTable table, byte encoded, char decoded, byte uppercase)
    {
        Assert.Equal(decoded, table.GetCharFromByte(encoded));
        Assert.True(table.TryGetCharToByteUpperCase(decoded, out var actual));
        Assert.Equal(uppercase, actual);
    }
}

#endif
