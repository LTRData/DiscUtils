using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class ReconciliationTests : IDisposable
{
    private const string Empty = "{'open':'ok','cases':[]}";
    private const string Named = "{'id':'X','paths':['/a'],'result':'reads-as-valid'}";
    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    [Fact]
    public void SelectionKeepsEveryProblemAndRunsValidNamesOnce()
    {
        Add("a");
        _made.Manifest("missing");
        _made.Manifest("invalid", "{'open':'invalid','cases':[]}");
        var names = new[] { "missing", "a", "a", " ", "invalid", "unknown" };
        var set = _made.Set(only: names);
        names[1] = "changed";
        Assert.Equal(["a"], set.Fixtures);
        Assert.Equal(5, set.Scope.Problems.Count);
        Assert.Equal(["a", "invalid", "missing", "unknown"], set.Scope.Selected);
        Assert.Equal(["invalid", "missing", "unknown"], set.Scope.Errors.Keys);
        Assert.True(set.Subset);
        _made.Manifest("a");
        Assert.Throws<InvalidDataException>(() => set.Load("a"));
    }

    [Fact]
    public void EmptyAndUnresolvedFoldersAreInvalid()
    {
        Assert.NotEmpty(_made.Set().Scope.Problems);
        Add("a");
        Assert.Single(_made.Set(images: Path.Combine(_made.Folder, "missing")).Scope.Problems);
        Assert.Empty(_made.Set(only: [" "]).Fixtures);
        Assert.Empty(new CorpusSet("selftest", Path.Combine(_made.Folder, "missing")).Fixtures);
    }

    [Fact]
    public void OnlyDistinctNamedCasesWithinEachFixtureAreRepresentable()
    {
        foreach (var name in new[] { "a", "b" })
        {
            _made.Add(name, $"{{'open':'ok','cases':[{Named}]}}", [TemporarySet.Volume]);
        }

        _made.Add("duplicate", $"{{'open':'ok','cases':[{Named},{Named}]}}", [TemporarySet.Volume]);
        _made.Add("reserved", "{'open':'ok','cases':[{'id':'-','volume':true,'result':'reads-as-valid'}]}", [TemporarySet.Volume]);
        var set = _made.Set();
        Assert.Equal(["a", "b"], set.Fixtures);
        Assert.Equal(2, set.Scope.Errors.Count);
    }

    [Fact]
    public void FailedAndHiddenObservationsCannotRetireNamedOrDashFailures()
    {
        var file = Path.Combine(_made.Folder, "prior.tsv");
        File.WriteAllText(file, "# fixture\tcase\tverdict\tkinds\na\tX\twrong\tsize\na\t-\twrong\textra\n");
        var prior = Baseline.Load(file);
        var fixture = _made.Add("a", $"{{'open':'ok','cases':[{Named}]}}", [TemporarySet.Volume, "{'path':'/a','hidden':true}"]);
        var result = Judge.Of(new SelfTestFormat(), fixture, new(true, null, [TemporarySet.Json(TemporarySet.Volume)], [], true, 1));
        Assert.Equal("hidden", result.Coverage.Reasons["X"]);
        Assert.Equal(Verdict.NotTested, Assert.Single(result.Cases).Verdict);
        var changes = prior.Compare(result);
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal("not-tested", c.Now));
        var projected = prior.With([result], new HashSet<string>());
        Assert.True(projected.Has("a", "X"));
        Assert.True(projected.Has("a", "-"));
    }

    [Fact]
    public void ARefusalCanSatisfyACaseWhileBlockingAnother()
    {
        var fixture = _made.Add("a", $"{{'open':'refuses','cases':[{{'id':'R','volume':true,'result':'refuses'}},{Named}]}}",
            [TemporarySet.Volume, "{'path':'/a'}"]);
        var result = Judge.Of(new SelfTestFormat(), fixture, new(false, "refused", [], [], true, 1));
        Assert.Equal([Verdict.Right, Verdict.NotTested], result.Cases.Select(c => c.Verdict));
        Assert.False(result.Incomplete);
        Assert.Equal("allowed-refusal", result.Coverage.Reasons["X"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task FailureDoesNotDiscardCompletedRows(int parallel)
    {
        Add("b");
        _made.Add("a", Empty, [TemporarySet.Volume]);
        var set = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, parallel))
        {
            var bad = run.Result("a");
            var good = run.Result("b");
            await Assert.ThrowsAsync<InvalidOperationException>(() => bad);
            Assert.Equal("-", Assert.Single((await good).Cases).Case);
        }

        var record = Completion(set);
        Assert.False((bool)record["ScopeAccounted"]!);
        var fixtures = record["Fixtures"]!.AsArray();
        Assert.Equal(["faulted", "judged"], fixtures.Select(f => (string)f!["State"]!));
        Assert.NotEmpty((string)fixtures[0]!["Error"]!);
        Assert.Single(fixtures[1]!["Attempts"]!.AsArray());
    }

    [Fact]
    public async Task QueuedTasksSettleOnCancellation()
    {
        Add("a");
        Add("b");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var set = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 1, cancel.Token))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Result("a"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Result("b"));
        }

        Assert.All(Completion(set)["Fixtures"]!.AsArray(), f => Assert.Equal("cancelled-before-start", (string?)f!["State"]));
    }

    [Fact]
    public async Task DisposalSettlesActiveAndWaitingTasks()
    {
        _made.Add("a", Empty, [TemporarySet.Volume], "'do=hang-open'");
        Add("b");
        var set = Reporting();
        var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 1);
        var active = run.Result("a");
        var queued = run.Result("b");
        run.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False((bool)Completion(set)["ExecutionComplete"]!);
    }

    [Fact]
    public void AnUnusedRunLeavesEvidenceAndCannotOverwriteAnotherRun()
    {
        Add("a");
        var set = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(set, Baseline.Empty, 1))
        {
            Assert.Throws<IOException>(() => Report(set, Baseline.Empty));
            Assert.False(File.Exists(Path.Combine(Folder(set), "completion.json")));
        }

        Assert.Equal("not-started", (string?)Completion(set)["Fixtures"]![0]!["State"]);
        Assert.Throws<IOException>(() => Report(set, Baseline.Empty));
        var next = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(next, Baseline.Empty, 1))
        {
        }

        Assert.NotEqual(Folder(set), Folder(next));
        Assert.NotNull(Completion(set));
        Assert.NotNull(Completion(next));
    }

    [Fact]
    public async Task PinnedInventoryDetectsOmissionsEvenWhenAllRemainingRowsMatch()
    {
        Add("a");
        Add("b");
        var first = Reporting();
        using (var run = new CorpusRun<SelfTestFormat>(first, Baseline.Empty, 1))
        {
            await run.Result("a");
            await run.Result("b");
        }

        var record = Completion(first);
        Assert.True((bool)record["ExecutionComplete"]!);
        Assert.False((bool)record["FullyObserved"]!);
        Assert.Equal("unverified", (string?)record["Inventory"]);
        var inventory = Path.Combine(Folder(first), "coverage.jsonl");
        File.Delete(Path.Combine(_made.Folder, "b.manifest.json"));
        var next = Reporting(inventory);
        var baseline = Baseline.Load(Path.Combine(Folder(first), Baseline.FileName));
        Assert.Throws<InvalidDataException>(() => new CorpusRun<SelfTestFormat>(next, baseline, 6));
        Assert.False(File.Exists(Path.Combine(Folder(next), "completion.json")));
    }

    [Fact]
    public void ANewlyHiddenCaseChangesTheInventoryWithoutChangingTheFailureList()
    {
        var fixture = _made.Add("a", $"{{'open':'ok','cases':[{Named}]}}", [TemporarySet.Volume, "{'path':'/a'}"]);
        BaselineIntegrityTests.PinListing(_made);
        var original = Reporting();
        var report = Report(original, Baseline.Empty);
        var format = new SelfTestFormat();
        var job = new FixtureExecution("a") { Requested = true, State = "judged" };
        var answer = new Answer(true, null, [TemporarySet.Json(TemporarySet.Volume), TemporarySet.Json("{'path':'/a'}")], [], true, 1);
        job.Source.SetResult(Judge.Of(format, fixture, answer));
        report.Finish(format, new Dictionary<string, FixtureExecution> { ["a"] = job }, Baseline.Empty);
        var inventory = Path.Combine(Folder(original), "coverage.jsonl");

        var next = Reporting(inventory);
        var baseline = Baseline.Load(Path.Combine(Folder(original), Baseline.FileName));
        var changed = Report(next, baseline);
        File.WriteAllLines(Path.Combine(_made.Folder, "a.jsonl"), ["{\"volume\":{}}", "{\"path\":\"/a\",\"hidden\":true}"]);
        var hidden = new FixtureExecution("a") { Requested = true, State = "judged" };
        hidden.Source.SetResult(Judge.Of(format, next.Load("a"), answer));
        Assert.Throws<InvalidDataException>(() => changed.Finish(format, new Dictionary<string, FixtureExecution> { ["a"] = hidden }, baseline));
        var record = Completion(next);
        Assert.True((bool)record["BaselineAgreement"]!);
        Assert.Equal("different", (string?)record["Inventory"]);
    }

    private static RunReport Report(CorpusSet set, Baseline baseline) => new(set, baseline, typeof(SelfTestFormat).Assembly, 1);

    private void Add(string name) => _made.Add(name, Empty, [TemporarySet.Volume], "'do=nothing'");

    private CorpusSet Reporting(string? inventory = null) => new("selftest", _made.Folder) { Report = _made.Folder, Inventory = inventory };

    private static string Folder(CorpusSet set) => Path.Combine(set.Report!, set.Format, $"net{Environment.Version.ToString(2)}", set.RunId.ToString("N"));

    private static JsonNode Completion(CorpusSet set) => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder(set), "completion.json")))!;
}
