using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class QualificationIdentityTests : IDisposable
{
    private const string Header = "# fixture\tcase\tverdict\tkinds\n";
    private readonly TemporarySet _made = new();

    private string Prior => Path.Combine(_made.Folder, "prior.tsv");
    private string Pin => Path.Combine(_made.Folder, "pin.jsonl");
    private string PinHash => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Pin)));
    private QualificationIdentity Identity(CorpusSet set) => new(set, Pin, PinHash, Prior);

    public void Dispose() => _made.Dispose();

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
        File.WriteAllText(Pin, JsonSerializer.Serialize(new
        {
            Format = "selftest", Name = "a", Manifest = _made.Set().Scope.Digests["a"], Cases = Array.Empty<string>()
        }));
        return new("selftest", _made.Folder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedBytesInvalidateBothPreflightAndCompletion(bool packed)
    {
        var set = Pinned(packed);
        var identity = Identity(set);
        identity.Recheck(set);
        var path = Path.Combine(_made.Folder, packed ? "a.jsonl.zst" : "a.jsonl");
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => identity.Recheck(set));
        Assert.Throws<InvalidDataException>(() => Identity(set));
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
        Assert.Throws<InvalidDataException>(() => Identity(set));
    }

    [Fact]
    public void PlainShadowAndSecondRootAreAmbiguous()
    {
        var set = Pinned(true);
        using var other = new TemporarySet();
        File.WriteAllText(Path.Combine(other.Folder, "a.jsonl"), "stale");
        var split = new CorpusSet(set.Format, _made.Folder, other.Folder);
        Assert.Throws<InvalidDataException>(() => Identity(split));
        File.WriteAllText(Path.Combine(_made.Folder, "a.jsonl"), "stale");
        Assert.Throws<InvalidDataException>(() => Identity(set));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("added")]
    [InlineData("inventory")]
    [InlineData("baseline")]
    public void RecheckDetectsDrift(string change)
    {
        var set = Pinned();
        var identity = Identity(set);
        switch (change)
        {
            case "manifest":
                File.AppendAllText(Path.Combine(_made.Folder, "a.manifest.json"), " ");
                break;
            case "added":
                _made.Add("b", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
                break;
            case "inventory":
                File.AppendAllText(Pin, " ");
                break;
            default:
                File.AppendAllText(Prior, "a\t-\twrong\tsize\n");
                break;
        }

        Assert.Throws<InvalidDataException>(() => identity.Recheck(set));
    }

    [Fact]
    public void AnUnpinnedOrIncompleteInventoryCannotAuthorizeComparison()
    {
        var set = Pinned();
        Assert.Throws<InvalidDataException>(() => new QualificationIdentity(set, Pin, new string('0', 64), Prior));
        _made.Add("b", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        Assert.Throws<InvalidDataException>(() => Identity(_made.Set()));
        // A declared subset remains an exact, explicitly narrower comparison.
        Assert.Equal(1, Identity(_made.Set(only: ["a"])).AssetCount);
    }

    [Fact]
    public void PartialResultsCannotProduceCompletionEvidence()
    {
        var set = Pinned();
        var identity = Identity(set);
        Assert.Throws<InvalidDataException>(() => identity.Complete(_made.Folder, set, []));
        Assert.False(File.Exists(Path.Combine(_made.Folder, "completion.json")));
    }

    [Fact]
    public void MissingBaselineCannotAuthorizeComparison()
    {
        var set = Pinned();
        File.Delete(Prior);
        Assert.Throws<FileNotFoundException>(() => Identity(set));
    }
}
