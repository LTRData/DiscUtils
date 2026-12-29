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
    [InlineData("nothing", true)]
    [InlineData("refuse", false)]
    public async Task IsolatedAndInProcessSummariesAgree(string mode, bool opened)
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], $"'do={mode}'");
        var here = new FixtureDiagnostics();
        var child = new FixtureDiagnostics();
        var format = new SelfTestFormat();
        var direct = FixtureReader.ReadHere(format, fixture.Set, "a", here);
        var answer = await FixtureReader.Read(format, fixture.Set, "a", ReaderLimits.Default, CancellationToken.None, child);
        Assert.Equal(opened, answer.Opened);
        Assert.Equal(direct.OpenError, answer.OpenError);
        var first = Assert.IsType<AttemptDiagnostics>(here.DebugPass);
        var worker = Assert.Single(answer.History);
        var second = Assert.IsType<AttemptDiagnostics>(worker.Diagnostics);
        Assert.Empty(direct.History);
        Assert.Equal(0, worker.ExitCode);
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
        Assert.Equal(1, result.Coverage.Hidden);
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
        Assert.False(result.Opened);
        Assert.Equal("empty", Assert.Single(result.Coverage.Gaps).Reason);
        Assert.Equal(Verdict.Right, Assert.Single(result.Cases).Verdict);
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
        var samples = new List<OperationSample>();
        long omitted = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            var data = new OperationDiagnostics();
            for (var i = 0; i < count; i++)
            {
                data.Sample(i, "open", text, "exception", text);
            }

            var attempt = new AttemptDiagnostics { Starts = 1 };
            attempt.Receive(OperationDiagnostics.Prefix + HalfPairs.ToJson(data) + "\t", 10);
            attempt.Finish(true, trace);
            samples.AddRange(attempt.Totals!.Samples);
            omitted += attempt.Totals.Omitted;
        }

        Assert.Equal(Math.Min(count * 2, 8), samples.Count);
        Assert.Equal(count * 2 - samples.Count, omitted);
        Assert.All(samples, sample => Assert.True(sample.Truncated));
        Assert.True(Encoding.UTF8.GetByteCount(HalfPairs.ToJson(samples)) <= 16384);
    }

    private const string Mount = "@ mount \"volume\"\t";
    private const string Volume = "{\"volume\":{}}\t";
    private const string Done = "# done\t";
    private static string Summary => OperationDiagnostics.Prefix + HalfPairs.ToJson(new OperationDiagnostics()) + "\t";

    [Theory]
    [InlineData("early")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("missing")]
    [InlineData("oversized")]
    [InlineData("mismatch")]
    [InlineData("more")]
    [InlineData("direct")]
    public void OptionalEvidenceCannotChangeCompletionOrLastMarker(string mode)
    {
        var attempt = new AttemptDiagnostics();
        var output = new WorkerOutput(attempt);
        output.Take(Mount);
        if (mode == "early")
        {
            output.Take(Summary);
        }

        output.Take(Volume);
        if (mode == "duplicate")
        {
            output.Take(Summary);
        }

        if (mode == "mismatch")
        {
            output.Take("@ read \"/a\"\t");
        }

        if (mode != "missing")
        {
            output.Take(mode switch
            {
                "oversized" => "%2 " + new string('x', 32769) + "\t",
                "malformed" => "%2 {\t",
                _ => Summary
            });
        }

        if (mode == "more")
        {
            output.Take("{\"path\":\"/a\"}\t");
        }

        output.Take(Done);
        attempt.Finish(output.Done, new());
        Assert.True(output.Done);
        Assert.Equal(mode == "mismatch" ? "read" : "mount", output.Operation);
        Assert.Equal(mode switch { "direct" => "received", "missing" => "missing", _ => "invalid" }, attempt.Summary);
        Assert.Equal(mode == "direct", attempt.Totals is not null);
        Assert.Throws<InvalidDataException>(() => output.Take(Summary));
    }

    [Fact]
    public void UnrequestedAndTornRecordsKeepRequiredGrammar()
    {
        var plain = new WorkerOutput();
        plain.Take(Mount);
        plain.Take(Volume);
        Assert.Throws<InvalidDataException>(() => plain.Take(Summary));
        var trace = new AttemptDiagnostics();
        var requested = new WorkerOutput(trace);
        requested.Take(Mount);
        requested.Take(Volume);
        requested.Take(Summary.TrimEnd('\t'));
        Assert.True(requested.Torn);
        Assert.Throws<InvalidDataException>(() => requested.Take(Done));
        trace.Finish(false, new());
        Assert.Equal("unavailable", trace.Summary);
    }

    [Theory]
    [InlineData("", "shortHole")]
    [InlineData("0", "shortHole")]
    [InlineData("01", "nonzeroHole")]
    [InlineData("00", "zeroSample")]
    public void ClippedHoleHasAnIndependentSampleOutcome(string bytes, string outcome)
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume,
            "{'path':'/a','type':'file','size':2,'content':{'sha256':'?','holes':[[0,3]]}}"]);
        var data = new OperationDiagnostics();
        var into = new Observation(new SelfTestFormat(), fixture, [], TextWriter.Null) { Diagnostics = data };
        var line = into.Add("/a");
        line["size"] = 2L;
        into.Content(line, () => new MemoryStream([.. bytes.Select(c => (byte)(c - '0'))]));
        Assert.Equal(1, data.Decisions["clippedHole"]);
        Assert.Equal(1, data.Decisions[outcome]);
    }

    private CorpusSet Reporting(params string[] names) =>
        new("selftest", _made.Folder, only: names) { Diagnostics = true, Report = _made.Folder };

    private static string Folder(CorpusSet set) =>
        Path.Combine(set.Report!, set.Format, $"net{Environment.Version.ToString(2)}", set.RunId.ToString("N"));

    private static JsonObject[] Rows(CorpusSet set) =>
        [.. File.ReadLines(Path.Combine(Folder(set), CorpusDiagnostics.FileName)).Select(line => JsonNode.Parse(line)!.AsObject())];

    [Fact]
    public async Task ReconcileRepeatedIdsMissingInputsAndDistinctRuns()
    {
        const string expect = "{'open':'ok','cases':[{'id':'shared','paths':['/a'],'result':'reads-as-valid'}]}";
        foreach (var name in new[] { "a", "b" })
        {
            _made.Add(name, expect, [TemporarySet.Volume], "'do=nothing'");
        }

        _made.Manifest("missing");
        async Task Check()
        {
            var set = Reporting("b", "missing", "unknown", "a");
            using (var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 2))
            {
                await Task.WhenAll(run.Result("a"), run.Result("b"));
            }

            var rows = Rows(set);
            Assert.Equal(2, (int)rows[0]["Version"]!);
            Assert.Equal(set.RunId, rows[0]["RunId"]!.GetValue<Guid>());
            Assert.Equal(set.RunId, rows[^1]["RunId"]!.GetValue<Guid>());
            Assert.Equal(4, (int)rows[^1]["Selected"]!);
            Assert.Equal(2, (int)rows[^1]["Attempts"]!);
            Assert.Equal(0, (int)rows[^1]["InvalidSummaries"]!);
            Assert.Equal(["a", "b"], rows.Where(row => (string?)row["Case"] == "shared").Select(row => (string)row["Fixture"]!));
            Assert.Equal(rows.Count(row => (string?)row["Kind"] == "case"), (int)rows[^1]["Cases"]!);
        }

        await Task.WhenAll(Check(), Check());
    }

    [Fact]
    public async Task MissingRequestedSummaryFailsOnlyAfterMandatoryReport()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], "'do=wire-normal'");
        var set = Reporting();
        var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 1);
        var result = await run.Result("a");
        Assert.Equal(WorkerStop.Completed, Assert.Single(result.History).Stop);
        Assert.Throws<InvalidDataException>(run.Dispose);
        Assert.True(File.Exists(Path.Combine(Folder(set), "completion.json")));
        Assert.Equal(1, (int)Rows(set)[^1]["InvalidSummaries"]!);
    }

    [Fact]
    public void ConfigurationAndPublicationAreExclusive()
    {
        void Start(CorpusSet set) => _ = new RunReport(set, Baseline.Empty, typeof(SelfTestFormat).Assembly, 1);
        Assert.Throws<InvalidOperationException>(() => Start(new("selftest", _made.Folder) { Diagnostics = true }));
        Assert.Throws<InvalidOperationException>(() => Start(new("selftest", _made.Folder) { Diagnostics = true, Candidate = true, Report = _made.Folder }));
        var set = Reporting();
        Start(set);
        var path = Path.Combine(Folder(set), CorpusDiagnostics.FileName);
        File.WriteAllText(path, "existing");
        Assert.Throws<IOException>(() => CorpusDiagnostics.Write(Folder(set), set, new Dictionary<string, FixtureExecution>(), Baseline.Empty, null, false));
        Assert.Equal("existing", File.ReadAllText(path));
    }
    [Fact]
    public async Task AnExitAfterSummaryCannotCertifyCompletion()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], "'do=wire-summary-crash'");
        var answer = await FixtureReader.Read(new SelfTestFormat(), _made.Set(), "a", ReaderLimits.Default,
            CancellationToken.None, new());
        var attempt = Assert.Single(answer.History);
        Assert.Equal("received", attempt.Diagnostics!.Summary);
        Assert.Equal(WorkerStop.Crash, attempt.Stop);
        Assert.False(answer.IsComplete);
    }

    [Fact]
    public async Task RetriesKeepTheirOwnStartsAndSkipCounts()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], "'do=hang'");
        var answer = await FixtureReader.Read(new SelfTestFormat(), _made.Set(), "a",
            ReaderLimits.Default with { Idle = TimeSpan.FromSeconds(2) }, CancellationToken.None, new());
        Assert.Equal([WorkerStop.Idle, WorkerStop.Completed], answer.History.Select(a => a.Stop));
        var first = answer.History[0];
        Assert.False(first.Final);
        Assert.Equal("unavailable", first.Diagnostics!.Summary);
        Assert.Null(first.Diagnostics.Totals);
        var retry = answer.History[1].Diagnostics!;
        Assert.Equal(6, retry.Starts);
        Assert.Equal(2, retry.Totals!.Operations["read"].Skipped);
    }

    [Fact]
    public async Task CancellationProducesNoInventedPassesOrVerdicts()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], "'do=nothing'");
        var set = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 1, new(true)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Result("a"));
        }

        var rows = Rows(set);
        Assert.Equal(["run", "fixture", "end"], rows.Select(row => (string)row["Kind"]!));
        Assert.Equal("cancelled-before-start", (string?)rows[1]["State"]);
        Assert.Equal(0, (int)rows[^1]["Judged"]!);
    }

    [Fact]
    public void PreserveThePrimaryErrorWhenBothReportsFail()
    {
        var set = Reporting();
        var report = new RunReport(set, Baseline.Empty, typeof(SelfTestFormat).Assembly, 1);
        File.WriteAllText(Path.Combine(Folder(set), "completion.json"), "old");
        File.WriteAllText(Path.Combine(Folder(set), CorpusDiagnostics.FileName + ".partial"), "unfinished");
        var error = Assert.Throws<IOException>(() => report.Finish(new SelfTestFormat(),
            new Dictionary<string, FixtureExecution>(), Baseline.Empty));
        Assert.IsType<IOException>(error.Data[nameof(CorpusDiagnostics)]);
        Assert.False(File.Exists(Path.Combine(Folder(set), CorpusDiagnostics.FileName)));
    }

    [Fact]
    public void InvalidCountersAndUnrecognizedKeysAreRejected()
    {
        var data = new OperationDiagnostics();
        data.For("read").Entered++;
        Assert.Null(OperationDiagnostics.Parse(HalfPairs.ToJson(data)));
        data.For("read").Threw++;
        data.Count("unexpected");
        Assert.Null(OperationDiagnostics.Parse(HalfPairs.ToJson(data)));
        data.Decisions.Clear();
        data.Omitted = long.MaxValue;
        data.Sample(0, "read", "/", "exception", "message");
        Assert.Null(OperationDiagnostics.Parse(HalfPairs.ToJson(data)));
    }
}
