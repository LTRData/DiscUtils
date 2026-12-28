using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using DiscUtils;
using DiscUtils.Ext;

namespace CorpusTests.Ext4;

/// <summary>ext4.</summary>
public sealed class Ext4Format : FileSystemFormat<ExtFileSystem>
{
    /// <inheritdoc />
    public override string Name => "ext4";

    /// <inheritdoc />
    public override IReadOnlyList<Gap> Gaps =>
    [
        new("mtime", "the reader takes the 32-bit seconds alone", TimeSpan.FromSeconds(1), Defect: true),
        new("atime", "the reader takes the 32-bit seconds alone", TimeSpan.FromSeconds(1), Defect: true),
        new("btime", "the reader gives the inode's change time as the creation time", Defect: true),
        new("ctime", "no API returns the change time"),
        new("xattrs", "extended attributes are not exposed"),
    ];

    // Share a directory's prefix between siblings. Only the active chain retains component arrays.
    private sealed class DirectoryFrame(long inode, string path, byte[][] components, List<(byte[] Name, long Inode)> children)
    {
        internal long Inode { get; } = inode;
        internal string Path { get; } = path;
        internal byte[][] Components { get; } = components;
        internal List<(byte[] Name, long Inode)> Children { get; } = children;
        internal int Next { get; set; }
    }

    internal override void Walk(ExtFileSystem fs, Observation into)
    {
        var stack = new Stack<DirectoryFrame>();
        var ancestors = new HashSet<long>();

        Visit("/", [], null);
        while (stack.TryPeek(out var directory))
        {
            if (directory.Next == directory.Children.Count)
            {
                ancestors.Remove(stack.Pop().Inode);
                continue;
            }

            var (name, inode) = directory.Children[directory.Next++];
            var path = directory.Path + "/" + Encoding.UTF8.GetString(name);
            Visit(path, [.. directory.Components, name], inode);
        }

        void Visit(string path, byte[][] components, long? listed)
        {
            var line = into.Add(path);
            if (components.Length > 0)
            {
                PreserveBytes(line, "name_raw", components[^1]);
            }

            ExtFileMetadata? metadata = null;
            if (!into.Step("lstat", line, () => metadata = fs.GetRawFileInfoNoFollow(components)) || metadata is null)
            {
                return;
            }

            var inode = metadata.UnixInfo.Inode;
            if (listed is not null && listed != inode)
            {
                into.Diagnostics?.Count("inodeMismatch");
                into.Fail(line, "lstat", $"Directory lists inode {listed}, lookup returned {inode}");
                return;
            }

            var type = DescribeUnix(metadata.UnixInfo, line);
            line["mtime"] = Observation.Time(metadata.LastWriteTimeUtc);
            line["atime"] = Observation.Time(metadata.LastAccessTimeUtc);
            line["btime"] = Observation.Time(metadata.CreationTimeUtc);
            if (type is "file" or "symlink")
            {
                line["size"] = metadata.Length;
            }

            if (type == "file")
            {
                into.Content(line, () => fs.OpenRawFile(components));
            }
            else if (type == "symlink")
            {
                into.Step("readlink", line, () =>
                {
                    var bytes = fs.ReadRawLink(components);
                    line["target"] = Encoding.UTF8.GetString(bytes);
                    PreserveBytes(line, "target_raw", bytes);
                });
            }
            else if (type == "dir" && CanEnter(path, into))
            {
                if (!ancestors.Add(inode))
                {
                    into.Loop(path, "directory links to an ancestor");
                    return;
                }

                var children = ReadNames(line, into, () => fs.GetRawDirectoryEntries(components),
                    static entry => (entry.GetNameBytes(), entry.Inode));
                stack.Push(new(inode, path == "/" ? "" : path, components, children));
            }
        }
    }

    // The reference uses replacement text for display and hex only for ill-formed UTF-8.
    private static void PreserveBytes(JsonObject line, string field, byte[] bytes)
    {
        if (!Utf8.IsValid(bytes))
        {
            line[field] = Convert.ToHexStringLower(bytes);
        }
    }

    /// <inheritdoc />
    // The API takes one disk: an external journal, or the volume behind an image of a journal, is left aside.
    protected override Func<ExtFileSystem> Opening(Fixture fixture, FixtureDisks disks)
    {
        var volume = disks.Image.Content;
        return () => new(volume, new FileSystemParameters());
    }
}
