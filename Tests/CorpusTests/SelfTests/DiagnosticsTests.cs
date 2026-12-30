using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    [Fact]
    public void OperationsKeepStartIdentityAndRepeatedSkips()
    {
        const string path = "/a\t\0\udc00";
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var data = new OperationDiagnostics();
        var into = new Observation(new SelfTestFormat(), fixture, [new("hang", "read", path, "before")], TextWriter.Null)
        {
            Diagnostics = data
        };
        var line = into.Add(path);
        Assert.False(into.Step("read", line, () => throw new InvalidOperationException()));
        Assert.False(into.Step("read", line, () => throw new InvalidOperationException()));
        Assert.False(into.Step("lstat", line, () =>
        {
            line["path"] = "/after";
            Assert.True(into.Step("open", line, () => { }));
            throw new IOException("failure");
        }));
        into.Fail(line, "open", "manual");

        var copy = Assert.IsType<OperationDiagnostics>(OperationDiagnostics.Parse(HalfPairs.ToJson(data)));
        Assert.Equal(2, copy.Operations["read"].Skipped);
        Assert.Equal(0, copy.Operations["read"].Entered);
        Assert.Equal(1, copy.Operations["lstat"].Threw);
        Assert.Equal(1, copy.Operations["open"].ManualFailures);
        Assert.Equal(1, copy.Operations["open"].Returned);
        Assert.Equal(path, copy.Samples[2].Path);
        Assert.Equal(typeof(IOException).FullName, copy.Samples[2].ExceptionType);
        Assert.Equal("/after", copy.Samples[3].Path);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public void SamplesAreBoundedAcrossAttempts(int count)
    {
        var trace = new FixtureDiagnostics();
        var text = new string('\udc00', 1024);
        for (var pass = 0; pass < 2; pass++)
        {
            var data = new OperationDiagnostics();
            for (var i = 0; i < count; i++)
            {
                data.Sample(i, "open", text, "exception", text);
            }

            var attempt = trace.Begin(pass);
            attempt.TakeSummary(OperationDiagnostics.Prefix + HalfPairs.ToJson(data));
            trace.Finish(attempt, null);
        }

        var samples = trace.Attempts.SelectMany(a => a.Totals!.Samples).ToList();
        Assert.Equal(Math.Min(count * 2, 8), samples.Count);
        Assert.Equal(count * 2 - samples.Count, trace.Attempts.Sum(a => a.Totals!.Omitted));
        Assert.All(samples, sample => Assert.True(sample.Truncated));
        Assert.True(Encoding.UTF8.GetByteCount(HalfPairs.ToJson(samples)) <= 16384);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("truncated")]
    [InlineData("mismatch")]
    [InlineData("late")]
    public void InvalidEvidenceCannotChangeCompletionOrLastMarker(string mode)
    {
        var trace = new FixtureDiagnostics();
        var attempt = trace.Begin(0);
        var output = new FixtureReader.Output(attempt);
        const string marker = "@ mount \"volume\"\t";
        output.Take(marker);
        var data = new OperationDiagnostics();
        if (mode != "mismatch")
        {
            data.For("mount").Entered++;
            data.For("mount").Returned++;
        }

        var summary = OperationDiagnostics.Prefix + HalfPairs.ToJson(data);
        if (mode == "duplicate")
        {
            output.Take(summary + "\t");
        }

        if (mode is not ("missing" or "late"))
        {
            output.Take(mode == "truncated" ? summary : mode == "malformed" ? "%1 {\t" : summary + "\t");
        }

        output.Take("# done\t");
        if (mode == "late")
        {
            output.Take(summary + "\t");
        }

        output.Finish(trace);
        Assert.True(output.IsDone);
        Assert.Equal(marker, output.Place);
        Assert.Null(attempt.Totals);
        Assert.Equal(mode is "missing" or "truncated" ? "absent" : "invalid", attempt.Summary);
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("refuse", false)]
    public async Task IsolatedAndInProcessSummariesAgree(string mode, bool opened)
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], $"'do={mode}'");
        var here = new FixtureDiagnostics();
        var child = new FixtureDiagnostics();
        var format = new SelfTestFormat();
        var direct = FixtureReader.ReadInProcess(format, fixture.Set, "a", here);
        var answer = await FixtureReader.ReadAsync(format, fixture.Set, "a", ReaderLimits.Default, CancellationToken.None, child);
        Assert.Equal(opened, answer.Opened);
        Assert.Equal(direct.OpenError, answer.OpenError);
        var first = Assert.Single(here.Attempts);
        var second = Assert.Single(child.Attempts);
        Assert.Null(first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal("received", second.Summary);
        Assert.Equal(HalfPairs.ToJson(first.Totals), HalfPairs.ToJson(second.Totals));
        Assert.Equal(opened ? 8 : 1, second.Starts);
        Assert.Equal(opened ? 0 : 1, second.Totals!.Operations["mount"].Threw);
    }

    [Theory]
    [InlineData("/a", "exactPath")]
    [InlineData("/other", "folderSizeSearch")]
    public void ContentHintsAreDistinctEvenWhenHashesAgree(string path, string decision)
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume,
            $"{{'path':'{path}','type':'file','size':1,'content':{{'sha256':'?','holes':[[0,1]]}}}}"]);
        var data = new OperationDiagnostics();
        var into = new Observation(new SelfTestFormat(), fixture, [], TextWriter.Null) { Diagnostics = data };
        var line = into.Add("/a");
        line["size"] = 1L;
        into.Content(line, () => new MemoryStream([0]));
        Assert.Equal(1, data.Decisions[decision]);
        Assert.Equal(1, data.Decisions["holesProbed"]);
        Assert.Null(line["errors"]);
    }

    [Fact]
    public void CoverageKeepsHiddenBlockedAndInterruptedReasonsSeparate()
    {
        const string expect = "{'open':'ok','cases':[{'id':'child','paths':['/d/a'],'result':'reads-as-valid'}," +
            "{'id':'hidden','paths':['/other'],'result':'reads-as-valid'}]}";
        var fixture = _made.Add("a", expect, [TemporarySet.Volume, "{'path':'/d','type':'dir'}",
            "{'path':'/d/a','type':'file'}", "{'path':'/other','type':'file','hidden':true}"]);
        var trace = new FixtureDiagnostics();
        var answer = new Answer(true, null, [TemporarySet.Json(TemporarySet.Volume),
            TemporarySet.Json("{'path':'/d','type':'dir','errors':{'readdir':'x'}}")], [], false, 1);
        var result = Judge.Evaluate(new SelfTestFormat(), fixture, answer, trace);

        Assert.Equal(1, trace.BlockedPaths);
        Assert.Equal(1, trace.HiddenPaths);
        Assert.Equal(new CaseCoverage(false, false, true, true, true), trace.Coverage["child"]);
        Assert.Equal(new CaseCoverage(false, true, false, false, true), trace.Coverage["hidden"]);
        Assert.All(result.Cases.Where(c => c.Case != Judge.NoCase), c => Assert.Equal(Verdict.NotTested, c.Verdict));
    }

    private sealed class VolumeFormat : CorpusFormat<string>
    {
        public override string Name => "volumes";
        public override bool EmptyMeansRefused => true;
        public override IReadOnlyList<Gap> GapsOf(Fixture fixture) => [new("label", fixture.Name)];
        protected override Func<string> Opening(Fixture fixture, FixtureDisks disks) => () => "empty";
        protected override void Observe(string reader, Fixture fixture, Observation into)
        {
        }
    }

    [Fact]
    public void EmptyVolumePolicyAndEffectiveGapsAreRecordedAtJudgment()
    {
        var fixture = _made.Add("empty", "{'open':'refuses','cases':[{'id':'R','volume':true,'result':'refuses'}]}", [TemporarySet.Volume]);
        var trace = new FixtureDiagnostics();
        var answer = new Answer(true, null, [TemporarySet.Json(TemporarySet.Volume)], [], true, 1);
        var result = Judge.Evaluate(new VolumeFormat(), fixture, answer, trace);
        Assert.True(answer.Opened);
        Assert.False(trace.EffectiveOpen);
        Assert.Equal("empty", Assert.Single(trace.Gaps!).Reason);
        Assert.Equal(Verdict.Right, Assert.Single(result.Cases).Verdict);
    }

    [Fact]
    public void PublicationFailureDoesNotLeaveATemporaryReport()
    {
        var report = new CorpusDiagnostics(_made.Folder, _made.Set(), false);
        Directory.CreateDirectory(Path.Combine(_made.Folder, CorpusDiagnostics.FileName));
        // Moving a file onto an existing directory is an I/O failure on Unix,
        // but Windows can report access denied instead.
        var error = Record.Exception(() => report.Write([], Baseline.Empty, false));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Empty(Directory.GetFiles(_made.Folder, "*.tmp"));
    }

    [Fact]
    public async Task FailedWorkerIsNotARefusal()
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var trace = new FixtureDiagnostics();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FixtureReader.ReadAsync(new SelfTestFormat(), fixture.Set, "a", ReaderLimits.Default, CancellationToken.None, trace));
        var attempt = Assert.Single(trace.Attempts);
        Assert.Equal(CorpusWorker.Failed, attempt.ExitCode);
        Assert.Equal("workerFailure", attempt.Stop);
        Assert.False(attempt.Done);
        Assert.Null(attempt.LastMarker);
        Assert.Null(attempt.Totals);
    }

    [Fact]
    public void MissingInputsFaultsAndQueueSurviveAnEmptyResultSet()
    {
        _made.Add("fault", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        _made.Add("waiting", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        _made.Manifest("missing");
        var set = _made.Set(only: ["waiting", "unknown", "missing", "fault"]);
        var path = Path.Combine(_made.Folder, CorpusDiagnostics.FileName);
        File.WriteAllText(path, "old");
        var report = new CorpusDiagnostics(_made.Folder, set, false);
        Assert.False(File.Exists(path));
        report["fault"].State = "read";
        report["fault"].Fail(new IOException("setup"), false);
        report.Write([], Baseline.Empty, false);

        var rows = File.ReadLines(path).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        Assert.Equal("run", (string?)rows[0]["Kind"]);
        Assert.Contains(rows[0]["Problems"]!.AsArray(), problem => ((string?)problem)?.Contains("unknown", StringComparison.Ordinal) == true);
        Assert.Equal(["faulted", "missing", "unmatched", "cancelledBeforeStart"],
            rows.Skip(1).Take(4).Select(row => (string?)row["State"]));
        Assert.Equal("end", (string?)rows[^1]["Kind"]);
        Assert.Equal((string?)rows[0]["Run"], (string?)rows[^1]["Run"]);
        Assert.Equal(4, (int)rows[^1]["Selected"]!);
        Assert.False((bool)rows[^1]["LegacyWritten"]!);
        Assert.Empty(Directory.GetFiles(_made.Folder, "*.tmp"));
    }
}
