using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CorpusTests.SelfTests;

/// <summary>Exercise the actual process boundary with deliberately incomplete or contradictory output.</summary>
public sealed class WorkerProtocolTests : IDisposable
{
    private const string Mount = "@ mount \"volume\"\t\n";
    private const string Volume = "{\"volume\":{}}\t\n";
    private const string Done = "# done\t\n";
    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    // Only the self-test executable may emit synthetic records or exit the process.
    internal static void Emit(string mode)
    {
        if (!Environment.GetCommandLineArgs().Contains(CorpusWorker.Switch))
        {
            throw new InvalidOperationException();
        }

        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        var records = mode switch
        {
            "wire-empty" or "wire-start" or "wire-unknown" => "",
            "wire-summary-crash" => Mount + Volume + OperationDiagnostics.Prefix + HalfPairs.ToJson(new OperationDiagnostics()) + "\t\n",
            "wire-no-mount" => Volume + Done,
            "wire-no-volume" => Mount + Done,
            "wire-no-done" => Mount + Volume,
            "wire-twice" => Mount + Volume + Done + Done,
            "wire-after" => Mount + Volume + Done + Volume,
            "wire-torn" => Mount + Volume + "{\"path\":",
            "wire-bad" => Mount + "{bad}\t\n",
            "wire-order" => Mount + "{\"path\":\"/a\"}\t\n" + Volume + Done,
            "wire-repeat" => Mount + Mount + Volume + Done,
            "wire-marker" => Mount + "@ read oops\t\n" + Volume + Done,
            "wire-event" => Mount + "! {}\t\n" + Volume + Done,
            "wire-volume" => Mount + Volume + Volume + Done,
            "wire-garbage" => Mount + "ignored\n" + Volume + Done,
            "wire-timeout" => Mount,
            "wire-crash" => Mount + Volume + "@ read \"/a\"\t\n{\"path\":",
            _ => Mount + Volume + Done
        };
        output.Write(records);
        if (mode is "wire-late" or "wire-bad")
        {
            Console.Error.Write(new string('x', 100_000));
        }

        if (mode is "wire-stall" or "wire-start" or "wire-bad")
        {
            Thread.Sleep(TimeSpan.FromSeconds(15));
        }

        Environment.Exit(mode switch
        {
            "wire-late" => CorpusWorker.Failed,
            "wire-summary-crash" or "wire-unknown" or "wire-crash" or "wire-after-crash" => 9,
            "wire-timeout" => CorpusWorker.TimedOut,
            _ => 0
        });
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("no-mount")]
    [InlineData("no-volume")]
    [InlineData("no-done")]
    [InlineData("twice")]
    [InlineData("after")]
    [InlineData("torn")]
    [InlineData("order")]
    [InlineData("repeat")]
    [InlineData("marker")]
    [InlineData("event")]
    [InlineData("volume")]
    [InlineData("garbage")]
    [InlineData("after-crash")]
    [InlineData("late")]
    [InlineData("unknown")]
    public async Task InvalidCompletionFailsExecution(string mode)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(mode));
        Assert.True(error.Message.Length < 5000);
    }

    [Fact]
    public void TheLastPathPreservesEscapesAndHalfPairs()
    {
        var output = new WorkerOutput();
        output.Take(Mount.TrimEnd('\n'));
        var path = "/a \udc00\t\"";
        output.Take($"@ read {HalfPairs.ToJson(path)}\t");
        Assert.Equal(path, output.Path);
        output.Take("@ read \"/a b\"\t");
        Assert.Equal("/a b", output.Path);
    }

    [Fact]
    public void InvalidEscapesCannotBeHiddenByALaterMarker()
    {
        var output = new WorkerOutput();
        output.Take(Mount.TrimEnd('\n'));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => output.Take("@ read \"\\q\"\t"));
    }

    [Fact]
    public void InProcessReadingUsesTheSameProtocolWithoutWorkerHistory()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], "'do=nothing'");
        var answer = FixtureReader.ReadHere(new SelfTestFormat(), _made.Set(), "a");
        Assert.True(answer.IsComplete);
        Assert.True(answer.Opened);
        Assert.Empty(answer.History);
        Assert.Equal(4, answer.Lines.Count);
    }

    [Fact]
    public async Task ADeadlineWinsOverDone()
    {
        var answer = await Read("stall", ReaderLimits.Default with { Budget = TimeSpan.FromSeconds(1) });
        Assert.False(answer.IsComplete);
        var attempt = Assert.Single(answer.History);
        Assert.True(attempt.Done);
        Assert.True(attempt.Deadline);
        Assert.Equal(WorkerStop.Budget, attempt.Stop);
        Assert.Equal("timeout", Assert.Single(answer.Events).Kind);
    }

    [Fact]
    public async Task ATimeoutCannotPassAnEmptyBaseline()
    {
        var answer = await Read("timeout");
        var result = Judge.Of(new SelfTestFormat(), _made.Set().Load("a"), answer);
        var attempt = Assert.Single(result.History);
        Assert.False(attempt.Deadline);
        Assert.Equal(CorpusWorker.TimedOut, attempt.ExitCode);
        Assert.Equal(WorkerStop.Budget, attempt.Stop);
        Assert.Equal(Verdict.NotTested, Assert.Single(result.Cases).Verdict);
        Assert.Empty(Baseline.Empty.Compare(result));
        Assert.Throws<Xunit.Sdk.TrueException>(() => result.AssertMatchesBaseline(Baseline.Empty));
    }

    [Fact]
    public async Task ParserFailureReapsTheWorkerWithoutWaitingForItsBudget()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("bad", cancel: cancel.Token));
        var attempt = FailedAttempt(error);
        Assert.Equal(WorkerStop.Protocol, attempt.Stop);
        Assert.NotNull(attempt.ExitCode);
        Assert.False(attempt.Deadline);
    }

    [Fact]
    public async Task StartTimeoutIsNotAReaderHang()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("start", ReaderLimits.Default with { Start = TimeSpan.FromSeconds(1) }));
        var attempt = FailedAttempt(error);
        Assert.Equal(WorkerStop.StartTimeout, attempt.Stop);
        Assert.True(attempt.Deadline);
        Assert.Null(attempt.Operation);
    }

    [Fact]
    public async Task CancellationReapsTheChildEvenAfterDone()
    {
        using var cancel = new CancellationTokenSource();
        var reading = Read("stall", cancel: cancel.Token);
        cancel.CancelAfter(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        var attempt = FailedAttempt(error);
        Assert.Equal(WorkerStop.Cancelled, attempt.Stop);
        Assert.False(attempt.Deadline);
        Assert.NotNull(attempt.ExitCode);
    }

    [Fact]
    public async Task RepeatedCrashesKeepOnlyTheFinalPrefixAndDistinctSkipKeys()
    {
        var answer = await Read("crash");
        Assert.False(answer.IsComplete);
        Assert.Single(answer.Lines);
        Assert.Equal([0, 1, 1], answer.History.Select(a => a.SkipKeys));
        Assert.Equal([false, false, true], answer.History.Select(a => a.Final));
        Assert.All(answer.History, a =>
        {
            Assert.Equal(WorkerStop.Crash, a.Stop);
            Assert.Equal(9, a.ExitCode);
            Assert.Equal("/a", a.Path);
            Assert.Equal("read", a.Operation);
            Assert.Equal(1, a.Rows);
            Assert.True(a.Torn);
            Assert.False(a.Done);
        });
    }

    [Fact]
    public async Task LateFailureKeepsBoundedErrorText()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read("late"));
        var attempt = FailedAttempt(error);
        Assert.True(attempt.Done);
        Assert.Equal(WorkerStop.WorkerFailure, attempt.Stop);
        Assert.Equal(CorpusWorker.Failed, attempt.ExitCode);
        Assert.Equal(new string('x', 4000), attempt.Error);
    }

    private static WorkerAttempt FailedAttempt(Exception error) =>
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<WorkerAttempt>>(error.Data[nameof(WorkerAttempt)]));

    [Fact]
    public void ReaderCleanupPrecedesCompletion()
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        using var output = new StringWriter();
        Assert.Throws<IOException>(() => CorpusWorker.Read(new CleanupFormat(), fixture, [], output));
        Assert.DoesNotContain(Observation.Done, output.ToString(), StringComparison.Ordinal);
    }

    private sealed class CleanupFormat : CorpusFormat<BadReader>
    {
        public override string Name => "cleanup";

        protected override Func<BadReader> Opening(Fixture fixture, FixtureDisks disks) => static () => new BadReader();

        protected override void Observe(BadReader reader, Fixture fixture, Observation into) => into.Add("/a");
    }

    private sealed class BadReader : IDisposable
    {
        public void Dispose() => throw new IOException("reader cleanup failed");
    }

    private Task<Answer> Read(string mode, ReaderLimits? limits = null, CancellationToken cancel = default)
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], $"'do=wire-{mode}'");
        return FixtureReader.Read(new SelfTestFormat(), _made.Set(), "a", limits ?? ReaderLimits.Default, cancel);
    }
}
