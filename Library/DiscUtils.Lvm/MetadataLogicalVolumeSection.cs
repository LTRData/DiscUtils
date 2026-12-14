//
// Copyright (c) 2016, Bianco Veigel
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
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DiscUtils.Streams;
using LTRData.Extensions.Buffers;

namespace DiscUtils.Lvm;

internal class MetadataLogicalVolumeSection
{
    public string Name;
    public string Id;
    public Guid Identity;
    public LogicalVolumeStatus Status;
    public string[] Flags;
    public string CreationHost;
    public DateTime CreationTime;
    public ulong SegmentCount;
    public List<MetadataSegmentSection> Segments;
    public string UnsupportedParameter;

    internal void Parse(string head, TextReader data)
    {
        Span<byte> guidBuffer = stackalloc byte[16];
        var segments = new List<MetadataSegmentSection>();
        Name = head.AsSpan().Trim().TrimEnd('{').TrimEnd().ToString();
        string line;

        while ((line = Metadata.ReadLine(data)) != null)
        {
            if (line == "")
            {
                continue;
            }

            if (line.AsSpan().Contains("=".AsSpan(), StringComparison.Ordinal))
            {
                var parameter = Metadata.ParseParameter(line.AsMemory());
                switch (parameter.Key.ToString().ToLowerInvariant())
                {
                    case "id":
                        Id = Metadata.ParseStringValue(parameter.Value.Span);

                        EncodingUtilities
                            .GetLatin1Encoding()
                            .GetBytes(Id.Replace("-", "").AsSpan(0, 16), guidBuffer);

                        // Mark it as a version 4 GUID
                        guidBuffer[7] = (byte)((guidBuffer[7] | 0x40) & 0x4f);
                        guidBuffer[8] = (byte)((guidBuffer[8] | 0x80) & 0xbf);
                        Identity = MemoryMarshal.Read<Guid>(guidBuffer);
                        break;
                    case "status":
                        var values = Metadata.ReadArray(parameter.Value.Span, data);
                        foreach (var value in values)
                        {
                            Status |= value.ToLowerInvariant().Trim() switch
                            {
                                "read" => LogicalVolumeStatus.Read,
                                "write" => LogicalVolumeStatus.Write,
                                "visible" => LogicalVolumeStatus.Visible,
                                _ => LogicalVolumeStatus.Unsupported,
                            };
                        }

                        break;
                    case "flags":
                        Flags = Metadata.ReadArray(parameter.Value.Span, data);
                        break;
                    case "creation_host":
                        CreationHost = Metadata.ParseStringValue(parameter.Value.Span);
                        break;
                    case "creation_time":
                        CreationTime = Metadata.ParseDateTimeValue(parameter.Value.Span);
                        break;
                    case "segment_count":
                        SegmentCount = Metadata.ParseNumericValue(parameter.Value.Span);
                        break;
                    default:
                        UnsupportedParameter ??= parameter.Key.ToString();
                        if (parameter.Value.Span.StartsWith("[".AsSpan(), StringComparison.Ordinal))
                        {
                            Metadata.ReadArray(parameter.Value.Span, data);
                        }

                        break;
                }
            }
            else if (line.EndsWith('{'))
            {
                var segment = new MetadataSegmentSection();
                segment.Parse(line, data);
                segments.Add(segment);
            }
            else if (line.EndsWith('}'))
            {
                break;
            }
            else
            {
                throw new ArgumentOutOfRangeException(line, "unexpected input");
            }
        }

        segments.Sort(static (left, right) => left.StartExtent.CompareTo(right.StartExtent));
        Segments = segments;
    }
}

[Flags]
internal enum LogicalVolumeStatus
{
    None = 0x0,
    Read = 0x1,
    Write = 0x2,
    Visible = 0x4,
    Unsupported = 0x8,
}
