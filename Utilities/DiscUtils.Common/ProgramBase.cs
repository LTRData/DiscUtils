//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Reflection;
using DiscUtils.Streams;
using System.Linq;
using LTRData.Extensions.Buffers;
using LTRData.Extensions.Formatting;

namespace DiscUtils.Common;

public abstract class ProgramBase
{
    private CommandLineParser _parser;
    private CommandLineSwitch _outFormatSwitch;
    private CommandLineEnumSwitch<GenericDiskAdapterType> _adapterTypeSwitch;
    private CommandLineSwitch _userNameSwitch;
    private CommandLineSwitch _passwordSwitch;
    private CommandLineSwitch _partitionSwitch;
    private CommandLineSwitch _volumeIdSwitch;
    private CommandLineSwitch _diskSizeSwitch;
    private CommandLineSwitch _filenameEncodingSwitch;
    private CommandLineSwitch _helpSwitch;
    private CommandLineSwitch _quietSwitch;
    private CommandLineSwitch _verboseSwitch;
    private CommandLineSwitch _timeSwitch;
    private int _partition = -1;
    private long _diskSize;

    protected ProgramBase()
    {
    }

    protected string UserName { get; private set; }

    protected string Password { get; private set; }

    protected string OutputDiskType { get; private set; }

    protected string OutputDiskVariant { get; private set; }

    protected GenericDiskAdapterType AdapterType { get; private set; }

    protected bool Quiet => _quietSwitch.IsPresent;

    protected bool Verbose => _verboseSwitch.IsPresent;

    protected int Partition => _partition;

    protected string VolumeId { get; private set; }

    protected long DiskSize => _diskSize;

    protected VirtualDiskParameters DiskParameters => new()
    {
        AdapterType = AdapterType,
        Capacity = DiskSize,
    };

    protected FileSystemParameters FileSystemParameters => new()
    {
        FileNameEncoding = (_filenameEncodingSwitch != null && _filenameEncodingSwitch.IsPresent) ? Encoding.GetEncoding(_filenameEncodingSwitch.Value) : null,
    };

    protected abstract StandardSwitches DefineCommandLine(CommandLineParser parser);
    protected virtual string[] HelpRemarks => [];
    protected abstract void DoRun();

    protected void Run(string[] args)
    {
        _parser = new CommandLineParser(ExeName);

        var stdSwitches = DefineCommandLine(_parser);

        if ((stdSwitches & StandardSwitches.OutputFormatAndAdapterType) != 0)
        {
            _outFormatSwitch = OutputFormatSwitch();
            _adapterTypeSwitch = new CommandLineEnumSwitch<GenericDiskAdapterType>("a", "adaptortype", "type", GenericDiskAdapterType.Ide, "Some disk formats encode the disk type (IDE or SCSI) into the disk image, this parameter specifies the type of adaptor to encode.");

            _parser.AddSwitch(_outFormatSwitch);
            _parser.AddSwitch(_adapterTypeSwitch);
        }

        if ((stdSwitches & StandardSwitches.DiskSize) != 0)
        {
            _diskSizeSwitch = new CommandLineSwitch("sz", "size", "size", "The size of the output disk.  Use B, KB, MB, GB to specify units (units default to bytes if not specified).");
            _parser.AddSwitch(_diskSizeSwitch);
        }

        if ((stdSwitches & StandardSwitches.FileNameEncoding) != 0)
        {
            _filenameEncodingSwitch = new CommandLineSwitch(shortSwitches, "nameencoding", "encoding", "The encoding used for filenames in the file system (aka the codepage), e.g. UTF-8 or IBM437.  This is ignored for file systems have fixed/defined encodings.");
            _parser.AddSwitch(_filenameEncodingSwitch);
        }

        if ((stdSwitches & StandardSwitches.PartitionOrVolume) != 0)
        {
            _partitionSwitch = new CommandLineSwitch("p", "partition", "num", "The number of the partition to inspect, in the range 0-n.  If not specified, 0 (the first partition) is the default.");
            _volumeIdSwitch = new CommandLineSwitch("v", "volume", "id", "The volume id of the volume to access, use the VolInfo tool to discover this id.  If specified, the partition parameter is ignored.");

            _parser.AddSwitch(_partitionSwitch);
            _parser.AddSwitch(_volumeIdSwitch);
        }

        if ((stdSwitches & StandardSwitches.UserAndPassword) != 0)
        {
            _userNameSwitch = new CommandLineSwitch("u", "user", "user_name", "If using an iSCSI source or target, optionally use this parameter to specify the user name to authenticate with.  If this parameter is specified without a password, you will be prompted to supply the password.");
            _parser.AddSwitch(_userNameSwitch);
            _passwordSwitch = new CommandLineSwitch("pw", "password", "secret", "If using an iSCSI source or target, optionally use this parameter to specify the password to authenticate with.");
            _parser.AddSwitch(_passwordSwitch);
        }

        if ((stdSwitches & StandardSwitches.Verbose) != 0)
        {
            _verboseSwitch = new CommandLineSwitch("v", "verbose", null, "Show detailed information.");
            _parser.AddSwitch(_verboseSwitch);
        }

        _helpSwitch = new CommandLineSwitch(shortSwitchesArray, "help", null, "Show this help.");
        _parser.AddSwitch(_helpSwitch);
        _quietSwitch = new CommandLineSwitch("q", "quiet", null, "Run quietly.");
        _parser.AddSwitch(_quietSwitch);
        _timeSwitch = new CommandLineSwitch("time", null, "Times how long this program takes to execute.");
        _parser.AddSwitch(_timeSwitch);

        var parseResult = _parser.Parse(args);

        if (!_quietSwitch.IsPresent)
        {
            DisplayHeader();
        }

        if (_helpSwitch.IsPresent || !parseResult)
        {
            DisplayHelp();
            return;
        }

        if ((stdSwitches & StandardSwitches.OutputFormatAndAdapterType) != 0)
        {
            if (_outFormatSwitch.IsPresent)
            {
                var typeAndVariant = _outFormatSwitch.Value.Split('-', 2);
                OutputDiskType = typeAndVariant[0];
                OutputDiskVariant = (typeAndVariant.Length > 1) ? typeAndVariant[1] : "";
            }
            else
            {
                DisplayHelp();
                return;
            }

            if (_adapterTypeSwitch.IsPresent)
            {
                AdapterType = _adapterTypeSwitch.EnumValue;
            }
            else
            {
                AdapterType = GenericDiskAdapterType.Ide;
            }
        }

        if ((stdSwitches & StandardSwitches.DiskSize) != 0)
        {
            if (_diskSizeSwitch.IsPresent && !Utilities.TryParseDiskSize(_diskSizeSwitch.Value, out _diskSize))
            {
                DisplayHelp();
                return;
            }
        }

        if ((stdSwitches & StandardSwitches.PartitionOrVolume) != 0)
        {
            _partition = -1;
            if (_partitionSwitch.IsPresent && !int.TryParse(_partitionSwitch.Value, out _partition))
            {
                DisplayHelp();
                return;
            }

            VolumeId = _volumeIdSwitch.IsPresent ? _volumeIdSwitch.Value : null;
        }

        if ((stdSwitches & StandardSwitches.UserAndPassword) != 0)
        {
            UserName = null;

            if (_userNameSwitch.IsPresent)
            {
                UserName = _userNameSwitch.Value;

                if (_passwordSwitch.IsPresent)
                {
                    Password = _passwordSwitch.Value;
                }
                else
                {
                    Password = Utilities.PromptForPassword();
                }
            }
        }

        try
        {
            if (_timeSwitch.IsPresent)
            {
                var stopWatch = new Stopwatch();
                stopWatch.Start();
                DoRun();
                stopWatch.Stop();

                Console.WriteLine();
                Console.WriteLine($"Time taken: {stopWatch.Elapsed}");
            }
            else
            {
                DoRun();
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;

#if DEBUG
            Console.Error.WriteLine(ex.ToString());
#else
            foreach (var e in ex.Enumerate())
            {
                Environment.ExitCode = e.HResult;

                Console.Error.WriteLine(e.Message);
            }
#endif

            Console.ResetColor();
        }
    }

    protected void DisplayHelp()
    {
        _parser.DisplayHelp(HelpRemarks);
    }

    protected virtual void DisplayHeader()
    {
        Console.WriteLine($"{ExeName} v{Version}, available from https://github.com/LTRData/DiscUtils");
        Console.WriteLine("Copyright (c) Kenneth Bell, Olof Lagerkvist and contributors, 2008-2026");
        Console.WriteLine("Free software issued under the MIT License, see LICENSE.TXT for details.");
        Console.WriteLine();
    }

    protected static CommandLineParameter FileOrUriParameter(string paramName, string intro, bool optional)
    {
        return new CommandLineParameter(
            paramName,
            $"{intro}  This can be a file path or an iSCSI, NFS or ODS URL.  URLs for iSCSI LUNs are of the form: iscsi://192.168.1.2/iqn.2002-2004.example.com:port1?LUN=2.  Use the iSCSIBrowse utility to discover iSCSI URLs.  NFS URLs are of the form: nfs://host/a/path.vhd.  ODS URLs are of the form: ods://domain/host/volumename.",
            optional);
    }

    protected static CommandLineMultiParameter FileOrUriMultiParameter(string paramName, string intro, bool optional)
    {
        return new CommandLineMultiParameter(
            paramName,
            $"{intro}  This can be a file path or an iSCSI, NFS or ODS URL.  URLs for iSCSI LUNs are of the form: iscsi://192.168.1.2/iqn.2002-2004.example.com:port1?LUN=2.  Use the iSCSIBrowse utility to discover iSCSI URLs.  NFS URLs are of the form: nfs://host/a/path.vhd.  ODS URLs are of the form: ods://domain/host/volumename.",
            optional);
    }

    /// <summary>Creates the input disk type switch after the application has registered its disk providers.</summary>
    protected static CommandLineSwitch InputDiskTypeSwitch()
    {
        var types = VirtualDiskManager.SupportedDiskTypes.OrderBy(static type => type, StringComparer.OrdinalIgnoreCase);
        return new CommandLineSwitch("dt", "disktype", "type", $"Force the disk type (one of {string.Join(", ", types)}).");
    }

    /// <summary>
    /// Opens the requested disks read-only and keeps them open together for multi-disk volume discovery.
    /// Reports failed inputs with a nonzero exit code while still inspecting successfully opened disks.
    /// </summary>
    /// <param name="paths">Disk paths or URIs in command-line order.</param>
    /// <param name="diskType">The parsed input disk type switch. Omit the switch for automatic detection.</param>
    /// <param name="inspect">Receives the opened disks, which are disposed when the callback returns.</param>
    protected void InspectDisks(IEnumerable<string> paths, CommandLineSwitch diskType, Action<IReadOnlyList<(string Path, VirtualDisk Disk)>> inspect)
    {
        if (diskType.IsPresent && !VirtualDiskManager.SupportedDiskTypes.Contains(diskType.Value, StringComparer.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Unknown disk type '{diskType.Value}'. {diskType.FullDescription}");
            Environment.ExitCode = 1;
            return;
        }

        var disks = new List<(string Path, VirtualDisk Disk)>();
        try
        {
            foreach (var path in paths)
            {
                VirtualDisk disk;
                try
                {
                    disk = VirtualDisk.OpenDisk(path, diskType.Value, FileAccess.Read, UserName, Password, useAsync: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
                {
                    Console.Error.WriteLine($"Failed to open '{path}' as virtual disk: {e.Message}");
                    Environment.ExitCode = 1;
                    continue;
                }

                if (disk is null)
                {
                    Console.Error.WriteLine($"Failed to open '{path}' as virtual disk.");
                    Environment.ExitCode = 1;
                    continue;
                }

                disks.Add((path, disk));
            }

            if (disks.Count > 0)
            {
                inspect(disks);
            }
        }
        finally
        {
            foreach (var (_, disk) in disks)
            {
                disk.Dispose();
            }
        }
    }

    protected static void ShowProgress(string label, long totalBytes, DateTime startTime, object sourceObject, PumpProgressEventArgs e)
    {
        var progressLen = 55 - label.Length;

        var numProgressChars = (int)((e.BytesRead * progressLen) / totalBytes);
        var progressBar = new string('=', numProgressChars) + new string(' ', progressLen - numProgressChars);

        var now = DateTime.Now;
        var timeSoFar = now - startTime;

        var remaining = TimeSpan.FromMilliseconds((timeSoFar.TotalMilliseconds / e.BytesRead) * (totalBytes - e.BytesRead));

        Console.Write($"\r{label} ({(e.BytesRead * 100) / totalBytes,3}%)  |{progressBar}| {remaining:hh\\:mm\\:ss\\.f}");
    }

    private static CommandLineSwitch OutputFormatSwitch()
    {
        var outputTypes = new List<string>();
        foreach (var type in VirtualDiskManager.SupportedDiskTypes)
        {
            var variants = new List<string>(VirtualDisk.GetSupportedDiskVariants(type));
            if (variants.Count == 0)
            {
                outputTypes.Add(type.ToUpperInvariant());
            }
            else
            {
                foreach (var variant in variants)
                {
                    outputTypes.Add($"{type.ToUpperInvariant()}-{variant.ToLowerInvariant()}");
                }
            }
        }

        outputTypes.Sort();

        return new CommandLineSwitch(
            "of",
            "outputFormat",
            "format",
            $"Mandatory - the type of disk to output, one of {string.Join(", ", outputTypes.Take(outputTypes.Count - 1))} or {outputTypes[outputTypes.Count - 1]}.");
    }

    private string ExeName => GetType().Assembly.GetName().Name;

    private string Version
    {
        get
        {
            var appModuleVersion = GetType().Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>();

            var appVersion = appModuleVersion?.Version;

            return appVersion;
        }
    }

    private static readonly string[] shortSwitches = ["ne"];
    private static readonly string[] shortSwitchesArray = ["h", "?"];

    [Flags]
    protected internal enum StandardSwitches
    {
        Default = 0,
        UserAndPassword = 1,
        OutputFormatAndAdapterType = 2,
        Verbose = 4,
        PartitionOrVolume = 8,
        DiskSize = 16,
        FileNameEncoding = 32
    }
}
