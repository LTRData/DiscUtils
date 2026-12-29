using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class BaselineIntegrityTests : IDisposable
{
    private const string Header = "# fixture\tcase\tverdict\tkinds\n";
    private readonly TemporarySet _made = new();

    private string Prior => Path.Combine(_made.Folder, "prior.tsv");

    public void Dispose() => _made.Dispose();

    [Theory]
    [InlineData("")]
    [InlineData("a\tA\twrong\tsize")]
    [InlineData(Header + "a\tA\twrong")]
    [InlineData(Header + "a\tA\twrong\tsize\tother")]
    [InlineData(Header + "a\tA\tright\tsize")]
    [InlineData(Header + "a\tA\tnot-tested\tsize")]
    [InlineData(Header + "a\t\twrong\tsize")]
    [InlineData(Header + "a\tA\twrong\t")]
    [InlineData(Header + "a\tA\twrong\tsize,")]
    [InlineData(Header + "a\tA\twrong\tsize\n" + "a\tA\twrong\ttype")]
    public void MalformedListsAreNotEmptyBaselines(string text)
    {
        File.WriteAllText(Prior, text);
        Assert.Throws<InvalidDataException>(() => Baseline.Load(Prior));
    }

    [Fact]
    public void MissingAndReviewedEmptyAreDistinctAndKeysAreLocal()
    {
        Assert.Equal("missing", Baseline.Load(Prior).State);
        File.WriteAllText(Prior, Header);
        var empty = Baseline.Load(Prior);
        Assert.Equal("empty", empty.State);
        File.AppendAllText(Prior, "a\tA\twrong\tsize\nb\tA\twrong\ttype\n");
        Assert.False(empty.Unchanged());
        Assert.Equal(["a", "b"], Baseline.Load(Prior).Fixtures);
    }

    [Theory]
    [InlineData("wrong\tsize", true)]
    [InlineData("wrong\tmtime", false)]
    [InlineData("hang\thang", false)]
    [InlineData("crash\tcrash", false)]
    public void ClearingRequiresComparableEvidenceAndAnUnrestrictedProjection(string prior, bool comparable)
    {
        File.WriteAllText(Prior, Header + "a\t-\t" + prior);
        var baseline = Baseline.Load(Prior);
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        var result = new FixtureResult(fixture, true, null, [], [], 1)
        {
            Coverage = new() { Completed = true, Gaps = [new("mtime", "precision", TimeSpan.FromSeconds(1))] }
        };
        var kept = new HashSet<string> { "a" };
        Assert.Equal(comparable, Assert.Single(baseline.Compare(result)).IsFixed);
        Assert.True(baseline.Project([result], kept, true).Has("a", "-"));
        Assert.Equal(!comparable, baseline.With([result], kept).Has("a", "-"));
        var interrupted = result with { Coverage = new() };
        Assert.False(Assert.Single(baseline.Compare(interrupted)).IsFixed);
        Assert.True(baseline.With([interrupted], kept).Has("a", "-"));
    }

    internal static void PinListing(TemporarySet made, bool packed = false)
    {
        var path = Path.Combine(made.Folder, "a.manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        var listing = Path.Combine(made.Folder, "a.jsonl");
        var data = File.ReadAllBytes(listing);
        var view = manifest["views"]![0]!;
        view["bytes"] = data.Length;
        view["sha256"] = Convert.ToHexString(SHA256.HashData(data));
        if (packed)
        {
            var bytes = SeekableZstdStreamTests.Seekable(data);
            File.WriteAllBytes(listing + ".zst", bytes);
            File.Delete(listing);
            view["published"] = new JsonObject { ["bytes"] = bytes.Length, ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)) };
        }

        File.WriteAllText(path, manifest.ToJsonString());
    }

    private CorpusSet Pinned(bool packed = false)
    {
        _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        PinListing(_made, packed);
        File.WriteAllText(Prior, Header);
        return Inventory();
    }

    private CorpusSet Inventory()
    {
        var pin = Path.Combine(_made.Folder, "pin");
        File.WriteAllText(pin, JsonSerializer.Serialize(new
        {
            Format = "selftest", Name = "a", Manifest = _made.Set().Scope.Digests["a"], Cases = Array.Empty<string>()
        }));
        return new("selftest", _made.Folder) { Inventory = pin };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedBytesInvalidateBothPreflightAndCompletion(bool packed)
    {
        var set = Pinned(packed);
        var baseline = Baseline.Load(Prior);
        var identity = new QualificationIdentity(set, baseline);
        identity.Recheck(set, baseline);
        var path = Path.Combine(_made.Folder, packed ? "a.jsonl.zst" : "a.jsonl");
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => identity.Recheck(set, baseline));
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, baseline));
    }

    [Fact]
    public void AValidArchiveCannotMaskALogicalHashMismatch()
    {
        Pinned(true);
        var path = Path.Combine(_made.Folder, "a.manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["views"]![0]!["sha256"] = new string('0', 64);
        File.WriteAllText(path, manifest.ToJsonString());
        var set = Inventory();
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, Baseline.Load(Prior)));
    }

    [Fact]
    public void PlainShadowAndSecondRootAreAmbiguous()
    {
        var set = Pinned(true);
        var baseline = Baseline.Load(Prior);
        using var other = new TemporarySet();
        File.WriteAllText(Path.Combine(other.Folder, "a.jsonl"), "stale");
        var split = new CorpusSet(set.Format, _made.Folder, other.Folder) { Inventory = set.Inventory };
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(split, baseline));
        File.WriteAllText(Path.Combine(_made.Folder, "a.jsonl"), "stale");
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, baseline));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("added")]
    [InlineData("inventory")]
    [InlineData("baseline")]
    public void RecheckDetectsDrift(string change)
    {
        var set = Pinned();
        var baseline = Baseline.Load(Prior);
        var identity = new QualificationIdentity(set, baseline);
        switch (change)
        {
            case "manifest":
                File.AppendAllText(Path.Combine(_made.Folder, "a.manifest.json"), " ");
                break;
            case "added":
                _made.Add("b", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
                break;
            case "inventory":
                File.AppendAllText(set.Inventory!, " ");
                break;
            default:
                File.AppendAllText(Prior, "a\t-\twrong\tsize\n");
                break;
        }

        Assert.Throws<InvalidDataException>(() => identity.Recheck(set, baseline));
    }

    [Fact]
    public void StaleOwnersAndMissingBaselineBlockPreflight()
    {
        var set = Pinned();
        foreach (var row in new[] { "other\t-\twrong\tsize", "a\tgone\twrong\tsize" })
        {
            File.WriteAllText(Prior, Header + row);
            Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, Baseline.Load(Prior)));
        }

        File.Delete(Prior);
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, Baseline.Load(Prior)));
    }
}
