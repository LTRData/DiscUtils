using CompatibilityConsumer;
using DiscUtils;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Streams;

public class CrossTargetCompatibilityTest
{
    [Fact]
    public void ConsumerAndRuntimeUseTheIntendedTargets()
    {
        // A rebuild of the consumer for the host would bypass the extension calls under test.
        static string? Target(Type type) => type.Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;

#if NETFRAMEWORK
        Assert.Equal(".NETFramework,Version=v4.6", Target(typeof(LegacyConsumer)));
        Assert.True(LegacyConsumer.CheckDesktopContracts([11, 23]));
#else
        Assert.Equal(".NETStandard,Version=v2.0", Target(typeof(LegacyConsumer)));
#endif
        Assert.Equal(Target(GetType()), Target(typeof(StreamUtilities)));
        Assert.Equal(Target(GetType()), Target(typeof(IFileSystemWithEnumerationOptions)));
#if !NET46
        // Both namespaces are imported. Only the runtime assembly should add the legacy type.
        Assert.Equal(typeof(System.HashCode), typeof(HashCode));
        Assert.NotNull(typeof(CompatExtensions).Assembly.GetType("DiscUtils.Streams.Compatibility.HashCode"));
#endif
    }

    [Fact]
    public async Task LegacyStreamCallsPreserveContentAndFailures()
    {
        byte[] bytes = [11, 22, 33, 44];
        Assert.Equal(bytes, await LegacyConsumer.RoundTripAsync(bytes, CancellationToken.None));
        using var stream = new MemoryStream(bytes);
        Assert.Equal(new byte[] { 11, 22, 33 }, await LegacyConsumer.ReadExactlyAsync(stream, CancellationToken.None));
        stream.Position = 2;
        await Assert.ThrowsAsync<EndOfStreamException>(() => LegacyConsumer.ReadExactlyAsync(stream, CancellationToken.None));
        stream.Position = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LegacyConsumer.ReadExactlyAsync(stream, new CancellationToken(true)));
        Assert.Equal(2, stream.Position);
    }

    [Fact]
    public void LegacyConversionsPreserveSlicesAndDecoderState()
    {
        const string input = "Ångström";
        Assert.Equal(new[] { input, input, input }, LegacyConsumer.ConvertText(input.ToCharArray()));
        var decoder = Encoding.UTF8.GetDecoder();
        byte[] partial = [0xC3];
        Assert.Equal(0, DiscUtils.Streams.EncodingExtensions.GetCharCount(decoder, partial, false));
        Assert.Equal(1, DiscUtils.Streams.EncodingExtensions.GetCharCount(decoder, partial, true));

        byte[] buffer = [1, 0, 0, 0, 2];
        var actual = LegacyConsumer.FillAndHash(new Random(5), buffer);
        Assert.Equal(1, buffer[0]);
        Assert.Equal(2, buffer[4]);
        using var sha = SHA256.Create();
        Assert.Equal(sha.ComputeHash(buffer, 1, 3), actual);
    }

#if NETCOREAPP
    [Fact]
    public void NativeImplementationStillHandlesOptionsThroughInterface()
    {
        var root = Directory.CreateTempSubdirectory("discutils-enumeration-");
        try
        {
            root.CreateSubdirectory("subdir");
            File.WriteAllText(Path.Combine(root.FullName, "subdir", "item"), "data");
            using var native = new NativeFileSystem(root.FullName, true);
            IFileSystemWithEnumerationOptions fs = native;
            var options = new EnumerationOptions { RecurseSubdirectories = true };
            Assert.Single(fs.GetDirectories("", "*", options));
            Assert.Single(fs.GetFiles("", "*", options));
            Assert.Single(fs.GetFileSystemEntries("", "item", options));
        }
        finally
        {
            root.Delete(true);
        }
    }
#endif

    [Fact]
    public void LegacyImplementationLoadsAndRejectsUnsupportedOptions()
    {
        using var legacy = new LegacyFileSystem();
        IFileSystemWithEnumerationOptions fs = legacy;
        Assert.Empty(fs.GetFiles(string.Empty));
#if NETCOREAPP
        var options = new EnumerationOptions();
        Assert.Throws<NotSupportedException>(() => fs.GetDirectories("", "*", options));
        Assert.Throws<NotSupportedException>(() => fs.GetFiles("", "*", options));
        Assert.Throws<NotSupportedException>(() => fs.GetFileSystemEntries("", "*", options));
#endif
    }
}
