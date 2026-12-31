using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CorpusTests.SelfTests;

/// <summary>The child process, with readers that go wrong in each way.</summary>
public sealed class FixtureReaderTests : IDisposable
{
    // Much more than the readers need: the machine can be busy.
    private static readonly ReaderLimits Limits = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), 256L << 20);

    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    [Fact]
    public async Task ReadsAll()
    {
        var answer = await Read("nothing");

        Assert.True(answer.Opened);
        Assert.True(answer.IsComplete);
        Assert.Equal(1, answer.Attempts);
        Assert.Empty(answer.Events);
        Assert.Equal(["/a", "/b", "/c"], answer.Lines.Skip(1).Select(Judge.PathOf));
        Assert.All(answer.Lines.Skip(1), line => Assert.Null(line["errors"]));
    }

    [Fact]
    public async Task AnOpenThatThrowsIsARefusal()
    {
        var answer = await Read("refuse");

        Assert.False(answer.Opened);
        Assert.Equal("InvalidDataException: no volume", answer.OpenError);
        Assert.Empty(answer.Events);
    }

    [Theory]
    [InlineData("hang", true)]
    [InlineData("crash", false)]
    public async Task NamedAttributeRetriesPreserveTheEntireKey(string kind, bool diagnostics)
    {
        var trace = diagnostics ? new FixtureDiagnostics() : null;
        var answer = await Read(kind + "-key", diagnostics: trace);
        Assert.True(answer.IsComplete);
        Assert.Equal(2, answer.Attempts);
        var end = Assert.Single(answer.Events);
        Assert.Equal((kind, SelfTestFormat.Attribute, "/b"), (end.Kind, end.Operation, end.Path));
        Assert.NotNull(answer.Lines[2]["errors"]![SelfTestFormat.Attribute]);
        Assert.True((bool)answer.Lines[2]["sibling"]!);
        if (trace is not null)
        {
            Assert.True(trace.Attempts[0].MarkerTruncated);
            var counts = trace.Attempts[1].Totals!.Operations["getxattr"];
            Assert.Equal(1, counts.Skipped);
            Assert.Equal(1, counts.Returned);
        }
    }

    [Fact]
    public async Task AHangIsEndedAndLeftOutTheSecondTime()
    {
        var trace = new FixtureDiagnostics();
        var answer = await Read("hang", diagnostics: trace);
        Assert.Equal("hang", trace.Attempts[0].Stop);
        Assert.Null(trace.Attempts[0].Totals);
        Assert.Equal("/b", trace.Attempts[0].EndPath);
        Assert.Equal(1, trace.Attempts[1].SkipKeys);
        Assert.Equal(2, trace.Attempts[1].Totals!.Operations["read"].Skipped);

        Assert.True(answer.IsComplete);
        Assert.Equal(2, answer.Attempts);
        Assert.Equal(["hang read /b"], answer.Events.Select(e => $"{e.Kind} {e.Operation} {e.Path}"));
        Assert.Equal(["/a", "/b", "/c"], answer.Lines.Skip(1).Select(Judge.PathOf));
        Assert.NotNull(answer.Lines[2]["errors"]!["read"]);
    }

    [Fact]
    public async Task AHangOfTheOpeningIsNotTriedAgain()
    {
        var trace = new FixtureDiagnostics();
        var answer = await Read("hang-open", diagnostics: trace);
        Assert.Equal("mount", trace.StopReason);
        Assert.Null(Assert.Single(trace.Attempts).Totals);

        Assert.False(answer.IsComplete);
        Assert.Equal(1, answer.Attempts);
        Assert.Equal(["hang mount volume"], answer.Events.Select(e => $"{e.Kind} {e.Operation} {e.Path}"));
    }

    [Fact]
    public async Task AStackOverflowIsACrash()
    {
        var trace = new FixtureDiagnostics();
        var answer = await Read("overflow", diagnostics: trace);
        Assert.Equal("crash", trace.Attempts[0].Stop);
        Assert.True(trace.Attempts[1].Done);

        Assert.True(answer.IsComplete);
        Assert.Equal(2, answer.Attempts);
        Assert.Equal(["crash read /b"], answer.Events.Select(e => $"{e.Kind} {e.Operation} {e.Path}"));
        Assert.Equal(["/a", "/b", "/c"], answer.Lines.Skip(1).Select(Judge.PathOf));
    }

    [Fact]
    public async Task TooMuchMemoryIsAnErrorOfTheObject()
    {
        var trace = new FixtureDiagnostics();
        var answer = await Read("memory", diagnostics: trace);
        Assert.Equal(1, Assert.Single(trace.Attempts).Events["memory"]);

        Assert.True(answer.IsComplete);
        Assert.Equal(1, answer.Attempts);
        Assert.Equal(["memory read /b"], answer.Events.Select(e => $"{e.Kind} {e.Operation} {e.Path}"));
        Assert.Equal(4, answer.Lines.Count);
    }

    [Fact]
    public async Task AReaderThatGetsOnForeverIsNoHang()
    {
        var trace = new FixtureDiagnostics();
        var answer = await Read("slow", Limits with { Budget = TimeSpan.FromSeconds(12) }, trace);
        Assert.Equal("timeout", trace.StopReason);
        Assert.Null(Assert.Single(trace.Attempts).Totals);

        Assert.False(answer.IsComplete);
        Assert.Equal(1, answer.Attempts);
        var end = Assert.Single(answer.Events);
        Assert.Equal(("timeout", "/b"), (end.Kind, end.Path));
        Assert.Contains("/a", answer.Lines.Skip(1).Select(Judge.PathOf));
    }

    [Fact]
    public async Task AMistakeOfTheFormatIsNoRefusal()
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => FixtureReader.Read(new SelfTestFormat(), _made.Set(), "a", Limits, CancellationToken.None));
        Assert.Contains("no mount option do", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALargerListingHasMoreTimeAndMemory()
    {
        Assert.Equal(Limits, Limits.For(0));
        var more = Limits.For(100_000_000);
        Assert.Equal(TimeSpan.FromSeconds(125), more.Budget);
        Assert.True(more.HeapBytes > Limits.HeapBytes);
    }

    private Task<Answer> Read(string what, ReaderLimits? limits = null, FixtureDiagnostics? diagnostics = null)
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume], $"'do={what}'");
        return FixtureReader.ReadAsync(new SelfTestFormat(), _made.Set(), "a", limits ?? Limits, CancellationToken.None, diagnostics);
    }
}
