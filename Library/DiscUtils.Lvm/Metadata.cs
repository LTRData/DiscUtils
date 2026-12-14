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

using LTRData.Extensions.Buffers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiscUtils.Lvm;

internal class Metadata
{
    public DateTime CreationTime;
    public string CreationHost;
    public string Description;
    public string Contents;
    public int Version;
    public List<MetadataVolumeGroupSection> VolumeGroupSections;
    private static readonly double _maxSeconds = DateTime.MaxValue.Subtract(DateTimeOffset.FromUnixTimeMilliseconds(0).DateTime).TotalSeconds;

    public static Metadata Parse(string metadata)
    {
        using var reader = new StringReader(metadata);
        var result = new Metadata();
        result.Parse(reader);
        return result;
    }

    private void Parse(TextReader data)
    {
        var vgSection = new List<MetadataVolumeGroupSection>();

        while (ReadLine(data) is { } lineStr)
        {
            if (string.IsNullOrWhiteSpace(lineStr))
            {
                continue;
            }

            var line = lineStr.AsMemory();

            if (line.Span.Contains("=".AsSpan(), StringComparison.Ordinal))
            {
                var parameter = ParseParameter(line);
                switch (parameter.Key.ToString().ToLowerInvariant())
                {
                    case "contents":
                        Contents = ParseStringValue(parameter.Value.Span);
                        break;
                    case "version":
                        Version = (int)ParseNumericValue(parameter.Value.Span);
                        break;
                    case "description":
                        Description = ParseStringValue(parameter.Value.Span);
                        break;
                    case "creation_host":
                        CreationHost = ParseStringValue(parameter.Value.Span);
                        break;
                    case "creation_time":
                        CreationTime = ParseDateTimeValue(parameter.Value.Span);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(parameter.Key.ToString(), "Unexpected parameter in global metadata");
                }
            }
            else if (line.Span.EndsWith("{".AsSpan(), StringComparison.Ordinal))
            {
                var vg = new MetadataVolumeGroupSection();
                vg.Parse(line, data);
                vgSection.Add(vg);
            }
        }

        VolumeGroupSections = vgSection;
    }

    internal static string ReadLine(TextReader data)
    {
        var line = data.ReadLine();
        if (line == null)
        {
            return null;
        }

        return RemoveComment(line).Trim();
    }

    // LVM emits both inline arrays and lists with one or more entries per line.
    internal static string[] ReadArray(ReadOnlySpan<char> value, TextReader data)
    {
        if (value.Equals("[".AsSpan(), StringComparison.Ordinal) ||
            (value.StartsWith("[".AsSpan(), StringComparison.Ordinal) && value.EndsWith(",".AsSpan(), StringComparison.Ordinal)))
        {
            var list = new StringBuilder(value.ToString());
            while (ReadLine(data) is { } line)
            {
                if (line.EndsWith('}'))
                {
                    throw new InvalidDataException("Unterminated LVM array");
                }

                list.Append(' ').Append(line);
                if (line.EndsWith(']'))
                {
                    return ParseArrayValue(list.ToString().AsSpan());
                }
            }

            throw new InvalidDataException("Unterminated LVM array");
        }

        if (value.StartsWith("[".AsSpan(), StringComparison.Ordinal)
            && value.EndsWith("]".AsSpan(), StringComparison.Ordinal))
        {
            return ParseArrayValue(value);
        }

        throw new ArgumentException("Unsupported or invalid stripe format", nameof(value));
    }

    internal static string[] ParseArrayValue(ReadOnlySpan<char> value)
    {
        var values = value.Trim('[').Trim(']').ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = ParseStringValue(values[i].AsSpan());
        }

        return values;
    }

    internal static string ParseStringValue(ReadOnlySpan<char> value)
    {
        return value.Trim().Trim('"').ToString();
    }

    internal static DateTime ParseDateTimeValue(ReadOnlySpan<char> value)
    {
        var numeric = ParseNumericValue(value);
        if (numeric > _maxSeconds)
        {
            return DateTime.MaxValue;
        }

        return DateTimeOffset.FromUnixTimeSeconds((long)numeric).UtcDateTime;
    }

    internal static ulong ParseNumericValue(ReadOnlySpan<char> value)
    {
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP
        return ulong.Parse(value.Trim());
#else
        return ulong.Parse(value.Trim().ToString());
#endif
    }

    internal static KeyValuePair<ReadOnlyMemory<char>, ReadOnlyMemory<char>> ParseParameter(ReadOnlyMemory<char> line)
    {
        var index = line.Span.IndexOf('=');
        if (index < 0)
        {
            throw new ArgumentException("invalid parameter line", nameof(line));
        }

        return new(key: line[..index].Trim(), value: line[(index + 1)..].Trim());
    }

    internal static string RemoveComment(string line)
    {
        var index = line.IndexOf('#');
        if (index < 0)
        {
            return line;
        }

        return line[..index];
    }
}
