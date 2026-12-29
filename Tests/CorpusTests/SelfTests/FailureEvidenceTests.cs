using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class FailureEvidenceTests : IDisposable
{
    private const string Refusal = "{'open':'refuses','cases':[{'id':'R','volume':true,'result':'refuses'}]}";
    private const string Fault = "{'open':'ok','cases':[{'id':'A','paths':['/a'],'result':'error-on-access','lenient':[{'path':'/a','field':'errors','value':null}]}]}";
    private const string Bad = "{'path':'/a','type':'file','errors':{'read':'EIO'}}";
    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    [Theory]
    [InlineData("data", "Data", false)]
    [InlineData("io", "Io", false)]
    [InlineData("unsupported", "Unsupported", false)]
    [InlineData("argument", "Unattributed", false)]
    [InlineData("bug", "Programming", true)]
    [InlineData("cancel", "Interrupted", true)]
    [InlineData("dependency", "Dependency", true)]
    [InlineData("nested", "Programming", true)]
    public async Task RefusalRetainsTheComparisonButRequiresValidEvidence(string name, string kind, bool invalid)
    {
        var fixture = _made.Add(name, Refusal, [TemporarySet.Volume]);
        foreach (var here in new[] { true, false })
        {
            var result = await Read(fixture, here);
            Assert.Equal(Verdict.Right, Assert.Single(result.Cases).Verdict);
            var log = here ? result.InProcessFailures : Assert.Single(result.History).Failures;
            var failure = Assert.Single(log.Examples);
            Assert.Equal(("open", "mount", "volume", kind), (failure.Phase, failure.Operation, failure.Path, failure.Kind.ToString()));
            Assert.Equal(invalid, result.InvalidEvidence);
            if (name == "nested")
            {
                Assert.Equal(typeof(IOException).FullName, failure.Type);
                Assert.Equal(typeof(NullReferenceException).FullName, failure.Cause);
            }

            if (invalid)
            {
                Assert.Throws<Xunit.Sdk.FailException>(() => result.AssertMatchesBaseline(Baseline.Empty));
            }
            else
            {
                result.AssertMatchesBaseline(Baseline.Empty);
            }
        }
    }

    [Fact]
    public async Task ResourceExhaustionIsNotAnExpectedRefusal()
    {
        var result = await Read(_made.Add("resource", Refusal, [TemporarySet.Volume]));
        Assert.Equal(WorkerStop.Memory, Assert.Single(result.History).Stop);
        Assert.Equal(FailureKind.Resource, Assert.Single(result.History[0].Failures.Examples).Kind);
        Assert.Equal("memory", Assert.Single(result.Events).Kind);
        Assert.True(result.InvalidEvidence);
    }

    [Fact]
    public async Task AFailedObservationBlocksQualificationEvenWithNoBaselineDelta()
    {
        _made.Add("bug", Refusal, [TemporarySet.Volume]);
        var set = new CorpusSet("fault", _made.Folder) { Report = _made.Folder };
        using (var run = new CorpusRun<FaultFormat>(set, Baseline.Empty, 1))
        {
            var result = await run.Result("bug");
            Assert.Empty(Baseline.Empty.Compare(result));
            Assert.True(result.InvalidEvidence);
        }

        var path = Directory.GetFiles(_made.Folder, "completion.json", SearchOption.AllDirectories).Single();
        var report = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.True((bool)report["ScopeAccounted"]!);
        Assert.False((bool)report["ExecutionComplete"]!);
        Assert.False((bool)report["EligibleForRunnerCheck"]!);
        Assert.False((bool)report["BaselineAgreement"]!);
        Assert.Equal("bug", (string?)report["InvalidEvidence"]![0]);
        Assert.Equal("Programming", (string?)report["Fixtures"]![0]!["Attempts"]![0]!["Observations"]!["Examples"]![0]!["Kind"]);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("readdir")]
    [InlineData("open")]
    [InlineData("seek")]
    [InlineData("lstat")]
    public async Task AProgrammingFaultCannotSatisfyAnExpectedOperationFailure(string operation)
    {
        var fixture = _made.Add("op-" + operation, Fault, [TemporarySet.Volume, Bad]);
        var result = await Read(fixture);
        var failure = Assert.Single(Assert.Single(result.History).Failures.Examples);
        Assert.Equal((operation, "/a", FailureKind.Programming), (failure.Operation, failure.Path, failure.Kind));
        Assert.True(result.InvalidEvidence);
        Assert.Throws<Xunit.Sdk.FailException>(() => result.AssertMatchesBaseline(Baseline.Empty));
    }

    [Theory]
    [InlineData("explicit", "strict")]
    [InlineData("observed", "strict")]
    [InlineData("clean", "lenient")]
    public async Task ValidAlternativesRetainTheirAnswers(string name, string answer)
    {
        var result = await Read(_made.Add(name, Fault, [TemporarySet.Volume, Bad]));
        Assert.Equal(answer, Assert.Single(result.Cases).Answer);
        result.AssertMatchesBaseline(Baseline.Empty);
        if (name == "explicit")
        {
            Assert.Equal(FailureKind.Explicit, Assert.Single(result.History[0].Failures.Examples).Kind);
        }
    }

    [Theory]
    [InlineData("data", false)]
    [InlineData("bug", true)]
    public async Task AllFaultAndMixedCasesKeepDifferentGuideSemantics(string name, bool invalid)
    {
        var all = await Read(_made.Add(name, Fault, [TemporarySet.Volume, Bad]));
        Assert.Equal(Verdict.Right, Assert.Single(all.Cases).Verdict);
        Assert.Equal(invalid, all.InvalidEvidence);
        var mixed = Fault[..^2] + ",{'id':'B','paths':['/b'],'result':'reads-as-valid'}]}";
        var both = await Read(_made.Add(name, mixed, [TemporarySet.Volume, Bad, "{'path':'/b','type':'file'}"]));
        Assert.Equal([Verdict.Wrong, Verdict.Wrong], both.Cases.Select(c => c.Verdict));
        Assert.Equal(invalid, both.InvalidEvidence);
    }

    [Fact]
    public async Task AnEmptyVolumeListHasNoInventedException()
    {
        var result = await Read(_made.Add("empty", Refusal, [TemporarySet.Volume]));
        Assert.True(result.Coverage.WorkerOpened);
        Assert.False(result.Opened);
        Assert.Empty(result.History[0].Failures.Examples);
        result.AssertMatchesBaseline(Baseline.Empty);
    }

    [Fact]
    public async Task EarlierFaultsSurviveRetryAndCannotChangeTheProposedList()
    {
        var result = await Read(_made.Add("retry", Fault, [TemporarySet.Volume, Bad]));
        Assert.Equal(2, result.History.Count);
        Assert.True(result.History[0].Failures.Invalid);
        Assert.False(result.History[1].Failures.Invalid);
        Assert.True(result.InvalidEvidence);
        Assert.Empty(Baseline.Empty.With([result], new HashSet<string>()).Fixtures);
        var file = Path.Combine(_made.Folder, "prior.tsv");
        File.WriteAllText(file, "# fixture\tcase\tverdict\tkinds\nretry\tA\twrong\tsize\n");
        var prior = Baseline.Load(file);
        var proposal = prior.With([result], new HashSet<string>());
        proposal.Write(file);
        Assert.EndsWith("retry\tA\twrong\tsize\n", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("setup", "adapter-setup")]
    [InlineData("dispose", "reader-disposal")]
    public async Task WorkerFailuresDoNotReachJudgement(string name, string phase)
    {
        var fixture = _made.Add(name, Refusal, [TemporarySet.Volume]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(fixture));
        var attempt = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<WorkerAttempt>>(error.Data[nameof(WorkerAttempt)]));
        Assert.Equal(WorkerStop.WorkerFailure, attempt.Stop);
        Assert.Equal(phase, attempt.Fault?.Phase);
        Assert.Equal(typeof(InvalidDataException).FullName, attempt.Fault?.Type);
        Assert.False(attempt.Done);
    }

    [Fact]
    public async Task CappedExamplesRetainCountsAndDoNotMaskALateInvalidCategory()
    {
        var result = await Read(_made.Add("many", Fault, [TemporarySet.Volume, Bad]));
        var log = Assert.Single(result.History).Failures;
        Assert.Equal(20, log.Counts[FailureKind.Io]);
        Assert.Equal(4, log.Examples.Count);
        Assert.Equal("/\udc00", log.Examples.Last().Path);
        Assert.Equal(FailureEvidence.MessageLimit, log.Examples[0].Message.Length);
        Assert.True(log.Invalid);
    }

    [Fact]
    public async Task BackingReadFailuresAreVisibleEvenWhenSwallowed()
    {
        var fixture = _made.Add("a", Fault, [TemporarySet.Volume, Bad]);
        var into = new Observation(new FaultFormat(), fixture, [], TextWriter.Null);
        using var disk = new FixtureInput(new ThrowingStream([0], 0, 1), into);
        var bytes = new byte[1];
        Assert.True(into.Step("read", into.Add("/a"), () =>
        {
            Assert.Throws<IOException>(() => disk.Read(bytes, 0, 1));
            Assert.Throws<IOException>(() => disk.Read(bytes.AsSpan()));
        }));
        await Assert.ThrowsAsync<IOException>(() => disk.ReadAsync(bytes, 0, 1, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => disk.ReadAsync(bytes.AsMemory()).AsTask());
        Assert.True(into.Failures.Invalid);
        Assert.Equal(4, into.Failures.Counts[FailureKind.Backing]);
    }

    [Fact]
    public void ContentSeekAndProjectionFailuresHaveIndependentOrigins()
    {
        var fixture = _made.Add("a", Fault, [TemporarySet.Volume, Bad]);
        var into = new Observation(new FaultFormat(), fixture, [], TextWriter.Null);
        var line = into.Add("/a");
        line["size"] = 4L;
        into.Content(line, () => new BrokenSeek());
        Assert.Equal("seek", Assert.Single(into.Failures.Examples).Phase);
        Assert.False(into.Failures.Invalid);
        line["size"] = "invalid";
        into.Content(line, () => new MemoryStream());
        Assert.Equal("projection", into.Failures.Examples.Last().Phase);
        Assert.True(into.Failures.Invalid);
    }

    private sealed class BrokenSeek : MemoryStream
    {
        public override long Position
        {
            get => base.Position;
            set => throw new IOException("seek failed");
        }
    }

    [Fact]
    public void MissingOrInconsistentFailureCountsAreProtocolErrors()
    {
        var output = new WorkerOutput();
        output.Take("@ mount \"volume\"\t");
        output.Take("? " + HalfPairs.ToJson(FailureEvidence.From(new IOException(), "open", "mount", "volume")) + "\t");
        output.Take("{\"volume\":{}}\t");
        Assert.Throws<InvalidDataException>(() => output.Take("# done\t"));
        Assert.Throws<InvalidDataException>(() => output.Take("# failures {\"Io\":2}\t"));
    }

    private async Task<FixtureResult> Read(Fixture fixture, bool here = false)
    {
        var format = new FaultFormat();
        var set = _made.Set(format.Name);
        var answer = here ? FixtureReader.ReadHere(format, set, fixture.Name)
            : await FixtureReader.Read(format, set, fixture.Name, ReaderLimits.Default, CancellationToken.None);
        return Judge.Of(format, fixture, answer);
    }

    /// <summary>A volume adapter with controlled exceptions at distinct lifecycle boundaries.</summary>
    private sealed class FaultFormat : CorpusFormat<Reader>
    {
        public override string Name => "fault";

        public override bool EmptyMeansRefused => true;

        protected override Func<Reader> Opening(Fixture fixture, FixtureDisks disks)
        {
            if (fixture.Name == "setup")
            {
                throw new InvalidDataException();
            }

            return () => fixture.Name switch
            {
                "resource" => throw new OutOfMemoryException(),
                "data" => throw new InvalidDataException(),
                "io" => throw new IOException(),
                "unsupported" => throw new NotSupportedException(),
                "argument" => throw new ArgumentException(),
                "bug" => throw new NullReferenceException(),
                "cancel" => throw new OperationCanceledException(),
                "dependency" => throw new DllNotFoundException(),
                "nested" => throw new IOException("outer", new AggregateException(new IOException(), new NullReferenceException())),
                _ => new Reader(fixture.Name)
            };
        }

        protected override void Observe(Reader reader, Fixture fixture, Observation into)
        {
            var name = fixture.Name;
            if (name == "empty")
            {
                return;
            }

            var line = into.Add("/a");
            line["type"] = "file";
            if (name.StartsWith("op-", StringComparison.Ordinal))
            {
                into.Step(name[3..], line, () => throw new NullReferenceException());
            }
            else if (name == "explicit")
            {
                into.Fail(line, "read", "fault");
            }
            else if (name == "observed")
            {
                into.Step("read", line, () => throw new InvalidDataException());
            }
            else if (name == "many")
            {
                for (var i = 0; i < 20; i++)
                {
                    into.Step("read", line, () => throw new IOException(new string('x', 8192)));
                }

                into.Step("read", into.Add("/\udc00"), () => throw new NullReferenceException());
            }
            else if (name == "retry")
            {
                into.Step("read", line, () =>
                {
                    into.Step("read", line, () => throw new NullReferenceException());
                    Environment.Exit(9);
                });
            }
        }
    }

    private sealed class Reader(string name) : IDisposable
    {
        public void Dispose()
        {
            if (name == "dispose")
            {
                throw new InvalidDataException();
            }
        }
    }
}
