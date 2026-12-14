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
using LTRData.Extensions.Buffers;

namespace DiscUtils.Lvm;

internal class MetadataSegmentSection
{
    public string Name;
    public ulong StartExtent;
    public ulong ExtentCount;
    public SegmentType Type;
    public ulong StripeCount;
    public MetadataStripe[] Stripes;
    public ulong StripeSize;
    public ulong DeviceCount;
    public ulong RegionSize;
    public string[] Raid0Lvs;
    public string[] Raids;
    public string UnsupportedParameter;
    public string InvalidReason;

    internal void Parse(string head, TextReader data)
    {
        Name = head.AsSpan().Trim().TrimEnd('{').TrimEnd().ToString();

        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (Metadata.ReadLine(data) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.AsSpan().Contains("=".AsSpan(), StringComparison.Ordinal))
            {
                var parameter = Metadata.ParseParameter(line.AsMemory());
                var parameterValue = parameter.Value.Span;

                var key = parameter.Key.ToString();
                if (!fields.Add(key))
                {
                    InvalidReason = $"Duplicate segment field '{key}'";
                }

                try
                {
                    ParseField(key, parameterValue, data);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    InvalidReason = $"Invalid numeric value in '{key}'";
                }
            }
            else if (line.EndsWith('}'))
            {
                if (!fields.Contains("start_extent") || !fields.Contains("extent_count") || !fields.Contains("type"))
                {
                    InvalidReason = "Missing required segment field";
                }

                if (fields.Contains("device_count") && fields.Contains("stripe_count"))
                {
                    InvalidReason = "Conflicting device and stripe counts";
                }

                return;
            }
            else
            {
                throw new InvalidDataException("Unexpected input in LVM segment");
            }
        }

        throw new InvalidDataException("Unterminated LVM segment");
    }

    private void ParseField(string key, ReadOnlySpan<char> parameterValue, TextReader data)
    {
        switch (key.ToLowerInvariant())
        {
            case "start_extent":
                StartExtent = Metadata.ParseNumericValue(parameterValue);
                break;
            case "extent_count":
                ExtentCount = Metadata.ParseNumericValue(parameterValue);
                break;
            case "type":
                var type = Metadata.ParseStringValue(parameterValue);
                Type = ParseType(type);
                if (Type == SegmentType.None)
                {
                    UnsupportedParameter = type;
                }

                break;
            case "stripe_count":
                StripeCount = Metadata.ParseNumericValue(parameterValue);
                break;
            case "stripe_size":
                StripeSize = Metadata.ParseNumericValue(parameterValue);
                break;
            case "device_count":
                DeviceCount = Metadata.ParseNumericValue(parameterValue);
                break;
            case "region_size":
                RegionSize = Metadata.ParseNumericValue(parameterValue);
                break;
            case "raid0_lvs":
                Raid0Lvs = Metadata.ReadArray(parameterValue, data);
                break;
            case "raids":
                Raids = Metadata.ReadArray(parameterValue, data);
                break;
            case "stripes":
                var items = Metadata.ReadArray(parameterValue, data);
                if (items.Length % 2 != 0)
                {
                    InvalidReason = "Incomplete physical stripe pair";
                    break;
                }

                Stripes = new MetadataStripe[items.Length / 2];
                for (var i = 0; i < Stripes.Length; i++)
                {
                    Stripes[i] = new MetadataStripe();
                    Stripes[i].Parse(items[2 * i].AsSpan(), items[2 * i + 1].AsSpan());
                }

                break;
            default:
                // Preserve the enclosing VG and other LVs, but never guess a mapping.
                UnsupportedParameter ??= key;
                if (parameterValue.StartsWith("[".AsSpan(), StringComparison.Ordinal))
                {
                    Metadata.ReadArray(parameterValue, data);
                }

                break;
        }
    }

    private static SegmentType ParseType(string value) =>
        value switch
        {
            "striped" => SegmentType.Striped,
            "zero" => SegmentType.Zero,
            "error" => SegmentType.Error,
            "free" => SegmentType.Free,
            "snapshot" => SegmentType.Snapshot,
            "mirror" => SegmentType.Mirror,
            "raid0" => SegmentType.Raid0,
            "raid1" => SegmentType.Raid1,
            "raid10" => SegmentType.Raid10,
            "raid4" => SegmentType.Raid4,
            "raid5" => SegmentType.Raid5,
            "raid5_la" => SegmentType.Raid5La,
            "raid5_ra" => SegmentType.Raid5Ra,
            "raid5_ls" => SegmentType.Raid5Ls,
            "raid5_rs" => SegmentType.Raid5Rs,
            "raid6" => SegmentType.Raid6,
            "raid6_zr" => SegmentType.Raid6Zr,
            "raid6_nr" => SegmentType.Raid6Nr,
            "raid6_nc" => SegmentType.Raid6Nc,
            "thin-pool" => SegmentType.ThinPool,
            "thin" => SegmentType.Thin,
            _ => SegmentType.None,
        };
}

internal enum SegmentType
{
    //$ lvm segtypes, man(8) lvm
    None,
    Striped,
    Zero,
    Error,
    Free,
    Snapshot,
    Mirror,
    Raid0,
    Raid1,
    Raid10,
    Raid4,
    Raid5,
    Raid5La,
    Raid5Ra,
    Raid5Ls,
    Raid5Rs,
    Raid6,
    Raid6Zr,
    Raid6Nr,
    Raid6Nc,
    ThinPool,
    Thin,
}
