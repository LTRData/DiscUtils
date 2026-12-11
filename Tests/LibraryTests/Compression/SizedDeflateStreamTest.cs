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

using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using DiscUtils.Compression;
#if NETCOREAPP
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Compression;

public class SizedDeflateStreamTest
{
    /// <summary>
    /// The framework decoder produces the expected data from the same encoded members, independently
    /// of <see cref="SizedDeflateStream"/>.
    /// </summary>
    [Fact]
    public void FrameworkDecoderControl()
    {
        Assert.Equal(SizedDeflateStreamScenarios.FirstData, Decode(SizedDeflateStreamScenarios.FirstMember));
        Assert.Equal(SizedDeflateStreamScenarios.TailData, Decode(SizedDeflateStreamScenarios.TailMember));

        static byte[] Decode(byte[] member)
        {
            using var decoder = new DeflateStream(new MemoryStream(member), CompressionMode.Decompress);
            using var decoded = new MemoryStream();
            decoder.CopyTo(decoded);
            return decoded.ToArray();
        }
    }

    /// <summary>
    /// Compression mode forwards writes to the wrapped encoder; the framework decoder is the reference.
    /// </summary>
    [Fact]
    public async Task CompressModeForwardsWrites()
    {
        var data = SizedDeflateStreamScenarios.FirstData;
        var half = data.Length / 2;
        using var encoded = new MemoryStream();

        using (var stream = new SizedDeflateStream(encoded, CompressionMode.Compress, true, data.Length))
        {
            Assert.False(stream.CanRead);
            Assert.True(stream.CanWrite);
            stream.Write(data, 0, half);
            await stream.WriteAsync(data, half, data.Length - half);
            await stream.FlushAsync();
        }

        encoded.Position = 0;
        using var decoder = new DeflateStream(encoded, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        decoder.CopyTo(decoded);
        Assert.Equal(data, decoded.ToArray());
    }

#if NETCOREAPP
    /// <summary>Gets the names of all scenarios.</summary>
    public static TheoryData<string> Scenarios => SizedDeflateStreamScenarios.Group.GetNames();

    /// <summary>
    /// Runs each scenario in a child process, so that unbounded re-entry, which terminates the process
    /// with a stack overflow, fails only this test. The child must complete the scenario with the expected
    /// summary using the same runtime and the same DiscUtils.Core module.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public void ChildProcess(string scenario)
        => ChildProcessRunner.RunScenario(SizedDeflateStreamScenarios.Group, scenario);
#else
    /// <summary>Gets the names of the scenarios that cannot terminate the test process on regression.</summary>
    public static TheoryData<string> Scenarios
        => SizedDeflateStreamScenarios.Group.GetNames(s => !s.MayTerminateProcess);

    /// <summary>
    /// Runs the scenarios that cannot terminate the test process. Child processes are only supported on
    /// .NET (Core), so scenarios that read through asynchronous paths do not run on .NET Framework.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task InProcess(string scenario)
    {
        var entry = SizedDeflateStreamScenarios.Group.Scenarios[scenario];
        Assert.Equal(entry.Expected, await entry.Run());
    }
#endif
}
