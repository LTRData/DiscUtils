using System.IO;

namespace LibraryTests.Corpus;

/// <summary>Observer resource limits. A listing override does not change the reader or its format support.</summary>
internal readonly record struct CorpusLimits(int DirectoryEntries, int ReaderSeconds, int ListingSeconds)
{
    internal static CorpusLimits Default { get; } = new(1_000_000, 300, 15);

    // Task.Wait(TimeSpan) requires a timeout representable as signed milliseconds.
    private const int MaxTimeoutSeconds = int.MaxValue / 1000;

    internal void Validate()
    {
        if (DirectoryEntries <= 0 || ReaderSeconds is <= 0 or > MaxTimeoutSeconds ||
            ListingSeconds is <= 0 or > MaxTimeoutSeconds)
        {
            throw new InvalidDataException("Invalid corpus resource limits");
        }
    }

    internal string Describe()
        => $"directory entries={DirectoryEntries}, reader seconds={ReaderSeconds}, listing seconds={ListingSeconds}";
}