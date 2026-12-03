using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LibraryTests.Dataset;

/// <summary>
///     Checks a dataset against its list (<see cref="Dataset.ListFileName" />): every listed file is there with its length. A file with another
///     length is a rebuilt or damaged image; its content is checked by the tests that compare it with its manifest.
/// </summary>
internal static class DatasetChecks
{
    public static void ListedFilesHaveTheirLength(Dataset dataset)
    {
        var failures = new List<string>();

        foreach (var (path, length) in dataset.Files)
        {
            Assert.False(string.IsNullOrEmpty(path));
            if (dataset.IsExcluded(path)) continue;
            var info = new FileInfo(dataset.Full(path));

            if (!info.Exists)
            {
                failures.Add($"{path}: missing");
            }
            else if (info.Length != length)
            {
                failures.Add($"{path}: {info.Length} bytes, listed {length}");
            }
        }

        Assert.True(dataset.Files.Count > 0, $"{dataset.Root}\\{Dataset.ListFileName} lists no files.");
        Assert.True(failures.Count == 0, $"{failures.Count} difference(s):{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }
}