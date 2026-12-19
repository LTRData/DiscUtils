using System;
using System.Collections.Generic;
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
    internal const string ObservationField = "mapping-read-probe";

    private static IEnumerable<(long Offset, int Value)> ReadSamples(DiscFileSystem fs, string name, long[] offsets)
    {
        using var stream = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
        foreach (var offset in offsets)
        {
            stream.Position = offset;
            yield return (offset, stream.ReadByte());
        }
    }

    internal static string? Sample(DiscFileSystem fs, string name, long[] offsets)
    {
        foreach (var (offset, value) in ReadSamples(fs, name, offsets))
        {
            if (value != 0) { return $"expected zero at {offset}, read {value}"; }
        }

        return null;
    }

    // When the reference cannot establish hole contents, retain actual reads
    // and checked I/O refusals as evidence without making a zero assertion.
    internal static string Observe(DiscFileSystem fs, string name, long[] offsets)
    {
        var observations = new List<string>();
        try
        {
            foreach (var (offset, value) in ReadSamples(fs, name, offsets))
            {
                observations.Add($"offset {offset}={value}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            observations.Add($"{ex.GetType().Name}: {ex.Message}");
        }

        return string.Join(", ", observations);
    }

#if NETCOREAPP
    internal const string Switch = "--ext4-hole-probe";

    internal static void RunInChild(CorpusReport report, string fixture, string path, string name, long[] offsets, bool observeOnly)
    {
        var field = observeOnly ? ObservationField : "hole-sample";
        report.Field(field).Attempted++;
        var args = new List<string> { Switch, fixture, name };
        if (observeOnly)
        {
            args.Add("observe");
        }

        args.AddRange(offsets.Select(n => n.ToString(CultureInfo.InvariantCulture)));
        var result = ChildProcessRunner.Run(args, TimeSpan.FromSeconds(15));
        ReportChildResult(report, path, result, observeOnly);
    }

    internal static void ReportChildResult(CorpusReport report, string path, ChildProcessResult result, bool observeOnly)
    {
        var field = observeOnly ? ObservationField : "hole-sample";
        var marker = observeOnly ? "observation:" : "sample:";
        if (result.TimedOut)
        {
            report.Fail("timeout", path, field);
        }
        else if (result.Started && result.ExitCode == 0 && result.StandardOutput.StartsWith(marker, StringComparison.Ordinal))
        {
            var detail = result.StandardOutput.Substring(marker.Length).TrimEnd();
            if (observeOnly)
            {
                report.Note(field, path, detail);
            }
            else
            {
                report.Compare(field, path, detail.Length == 0, detail);
            }
        }
        else
        {
            var kind = result.ExitCode == 1 ? "error" : "probe-failure";
            report.Fail(kind, path, $"{field} {result.Describe()}");
        }
    }

    /// <summary>Child entry point. Reopen the read-only fixture and report the completed probe outcome.</summary>
    internal static int Run(string[] args)
    {
        try
        {
            using var image = CorpusFixture.OpenImage("ext4", args[1], stream => new ExtFileSystem(stream, new FileSystemParameters()));
            var observeOnly = args[3] == "observe";
            var offsets = args.Skip(observeOnly ? 4 : 3).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            Console.WriteLine(observeOnly
                ? "observation:" + Observe(image.FileSystem, args[2], offsets)
                : "sample:" + Sample(image.FileSystem, args[2], offsets));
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
