using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace CorpusTests.SelfTests;

/// <summary>All writes, including the native replacement primitive, use a private directory.</summary>
public sealed class PromotionTests : IDisposable
{
    private const string Header = "# fixture\tcase\tverdict\tkinds\n";
    private const string Row = "a\t-\twrong\tsize\n";
    private readonly TemporarySet _made = new();

    private string Target => Path.Combine(_made.Folder, Baseline.FileName);

    private static byte[] Before => Encoding.UTF8.GetBytes(Header + Row);
    private static byte[] After => Encoding.UTF8.GetBytes(Header);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public void Dispose() => _made.Dispose();

    [Fact]
    public void StageIsSortedExclusiveAndSeparate()
    {
        File.WriteAllText(Target, Header + "b\tA\twrong\ttype\n" + Row);
        var prior = Baseline.Load(Target);
        var hash = BaselinePromotion.Stage(_made.Folder, prior);
        var file = Path.Combine(_made.Folder, BaselinePromotion.CandidateFile);
        Assert.Equal(Header + Row + "b\tA\twrong\ttype\n", File.ReadAllText(file));
        Assert.Equal(hash, Hash(File.ReadAllBytes(file)));
        Assert.Throws<IOException>(() => BaselinePromotion.Stage(_made.Folder, Baseline.Empty));
        Assert.True(prior.Unchanged());
        Assert.Equal(hash, Hash(File.ReadAllBytes(file)));
    }

    [Theory]
    [InlineData("wrong\tsize", true)]
    [InlineData("wrong\tmtime", false)]
    [InlineData("crash\tcrash", false)]
    [InlineData("hang\thang", false)]
    public void OnlyAnAffirmativeFixCanRetireThePriorRow(string failure, bool allowed)
    {
        File.WriteAllText(Target, Header + "a\t-\t" + failure);
        var prior = Baseline.Load(Target);
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var clean = new FixtureResult(fixture, true, null, [new("-", Verdict.Right, [], null, [])], [], 1)
        {
            Coverage = new() { Completed = true, Gaps = [new("mtime", "precision")] }
        };
        Assert.Equal(allowed, BaselinePromotion.Comparable(prior, [clean]));
        Assert.False(BaselinePromotion.Comparable(prior, [clean with { Cases = [new("-", Verdict.NotTested, [], null, [])] }]));
        Assert.False(BaselinePromotion.Comparable(prior, [clean with { Coverage = new() }]));
        Assert.False(BaselinePromotion.Comparable(prior, [clean with { Coverage = new() { Completed = true, Hidden = 1 } }]));
        Assert.False(BaselinePromotion.Comparable(prior, []));
    }

    [Fact]
    public void NewObservedFailuresAreReviewable()
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var wrong = new FixtureResult(fixture, true, null, [new("-", Verdict.Wrong, ["size"], null, [])], [], 1)
        {
            Coverage = new() { Completed = true }
        };
        Assert.True(BaselinePromotion.Comparable(Baseline.Empty, [wrong]));
        Assert.Single(Baseline.Empty.Compare(wrong));
    }

    [Fact]
    public void PublicationLockIsWindowsOnlyAndReleasedOnFailure()
    {
        File.WriteAllBytes(Target, Before);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<InvalidOperationException>(() => Baseline.LockForWriting(Target));
            Assert.False(File.Exists(Target + ".lock"));
            return;
        }

        void FailUnderLock()
        {
            using var first = Baseline.LockForWriting(Target);
            Assert.Throws<InvalidOperationException>(() => Baseline.LockForWriting(Target));
            throw new InvalidDataException("validation failed");
        }

        Assert.Throws<InvalidDataException>(FailUnderLock);
        using var retry = Baseline.LockForWriting(Target);
        Assert.Equal(Before, File.ReadAllBytes(Target));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("denied")]
    [InlineData("full")]
    [InlineData("cancelled")]
    [InlineData("stale")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("wrong digest")]
    public void FailuresBeforeReplacementLeaveOldBytesAndAllowRetry(string fault)
    {
        File.WriteAllBytes(Target, Before);
        var bytes = fault switch
        {
            "malformed" => Encoding.UTF8.GetBytes(Row),
            "duplicate" => Encoding.UTF8.GetBytes(Header + Row + Row),
            _ => After
        };
        var expected = fault == "wrong digest" ? Hash(Before) : Hash(bytes);
        var prior = fault == "stale" ? Hash(After) : Hash(Before);
        var failure = Record.Exception(() => BaselinePromotion.Replace(Target, prior, bytes, expected, (file, data) =>
        {
            file.Write(data.AsSpan(0, data.Length - 1));
            switch (fault)
            {
                case "short":
                    return;
                case "denied":
                    throw new UnauthorizedAccessException();
                case "full":
                    throw new IOException("No space left");
                case "cancelled":
                    throw new OperationCanceledException();
                default:
                    file.WriteByte(data[^1]);
                    break;
            }
        }));
        Assert.IsType(fault switch
        {
            "denied" => typeof(UnauthorizedAccessException),
            "full" => typeof(IOException),
            "cancelled" => typeof(OperationCanceledException),
            _ => typeof(InvalidDataException)
        }, failure);
        Assert.Equal(Before, File.ReadAllBytes(Target));
        Assert.Empty(Directory.GetFiles(_made.Folder, "*.bak"));
        BaselinePromotion.Replace(Target, Hash(Before), After, Hash(After));
        Assert.Equal(After, File.ReadAllBytes(Target));
        Assert.Equal(Before, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_made.Folder, "*.bak"))));
    }

    [Fact]
    public void MissingTargetCannotBeBootstrapped()
    {
        Assert.Throws<IOException>(() => BaselinePromotion.Replace(Target, Hash(Before), After, Hash(After)));
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncorrectFinalOrBackupBytesAreReportedWithoutRecovery(bool damageBackup)
    {
        File.WriteAllBytes(Target, Before);
        var error = Assert.Throws<IOException>(() => BaselinePromotion.Replace(Target, Hash(Before), After, Hash(After),
            replace: (source, target, backup) =>
            {
                File.Replace(source, target, backup);
                File.AppendAllText(damageBackup ? backup : target, "!");
            }));
        Assert.IsType<InvalidDataException>(error.InnerException);
        var saved = Assert.Single(Directory.GetFiles(_made.Folder, "*.bak"));
        Assert.Equal(Header + (damageBackup ? "" : "!"), File.ReadAllText(Target));
        Assert.Equal(Header + Row + (damageBackup ? "!" : ""), File.ReadAllText(saved));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousFailureNeverTriggersAutomaticRollback(bool replaced)
    {
        File.WriteAllBytes(Target, Before);
        var error = Assert.Throws<IOException>(() => BaselinePromotion.Replace(Target, Hash(Before), After, Hash(After),
            replace: (source, target, backup) =>
            {
                if (replaced)
                {
                    File.Replace(source, target, backup);
                }

                throw new IOException("Interruption");
            }));
        Assert.Contains("No rollback", error.Message);
        Assert.Equal(replaced ? After : Before, File.ReadAllBytes(Target));
        var retained = Assert.Single(Directory.GetFiles(_made.Folder, replaced ? "*.bak" : "*.new"));
        Assert.Equal(replaced ? Before : After, File.ReadAllBytes(retained));
    }
}
