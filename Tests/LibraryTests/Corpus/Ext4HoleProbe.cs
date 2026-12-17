using System;
using System.IO;
using DiscUtils;
#if NETCOREAPP
using System.Globalization;
using System.Linq;
using DiscUtils.Ext;
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Corpus;

/// <summary>Check selected bytes independently of the data-range hash. A zero sample cannot prove an allocation map.</summary>
internal static class Ext4HoleProbe
{
    internal static string? Sample(DiscFileSystem fs, string name, long[] offsets)
    {
        using var stream = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
        foreach (var offset in offsets)
        {
            stream.Position = offset;
            var value = stream.ReadByte();
            if (value != 0) { return $"expected zero at {offset}, read {value}"; }
        }

        return null;
    }

#if NETCOREAPP
    internal const string Switch = "--ext4-hole-probe";

    internal static void CompareInChild(CorpusReport report, string fixture, string path, string name, long[] offsets)
    {
        report.Field("hole-sample").Attempted++;
        var result = ChildProcessRunner.Run([Switch, fixture, name, .. offsets.Select(n => n.ToString(CultureInfo.InvariantCulture))],
            TimeSpan.FromSeconds(15));
        if (result.TimedOut)
        {
            report.Fail("timeout", path, "hole-sample");
        }
        else if (result.ExitCode == 0 && result.StandardOutput.StartsWith("sample:", StringComparison.Ordinal))
        {
            var detail = result.StandardOutput.Substring("sample:".Length).TrimEnd();
            report.Compare("hole-sample", path, detail.Length == 0, detail);
        }
        else
        {
            var kind = result.ExitCode == 1 ? "error" : "probe-failure";
            report.Fail(kind, path, $"hole-sample {result.Describe()}");
        }
    }

    /// <summary>Child entry point. Reopen the read-only fixture independently. Emit a marker only after a completed read.</summary>
    internal static int Run(string[] args)
    {
        try
        {
            using var image = CorpusFixture.OpenImage("ext4", args[1], stream => new ExtFileSystem(stream, new FileSystemParameters()));
            var difference = Sample(image.FileSystem, args[2], args.Skip(3).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray());
            Console.WriteLine("sample:" + difference);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
#endif
}
