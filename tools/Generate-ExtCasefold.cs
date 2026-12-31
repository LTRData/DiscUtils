// Copy to an empty scratch directory to isolate SDK outputs. With the .NET 11 SDK run
// dotnet run --file Generate-ExtCasefold.cs -- <UCD directory> <path to Casefold121.bin>
// Inputs from https://www.unicode.org/Public/12.1.0/ucd/ only. See DiscUtils.Ext/Unicode-LICENSE.txt.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

if (args.Length != 2)
{
    throw new ArgumentException("Expected a Unicode 12.1 UCD directory and output file.");
}

var mappings = new SortedDictionary<int, int[]>();
var classes = new Dictionary<int, byte>();
var ignored = new Dictionary<int, int>();
foreach (var fields in Rows("UnicodeData.txt", "93AB1ACD8FD9D450463B50AE77EAB151A7CDA48F98B25B56BAED8070F80FC936"))
{
    var scalar = Hex(fields[0]);
    var combining = byte.Parse(fields[3], CultureInfo.InvariantCulture);
    if (combining != 0)
    {
        classes.Add(scalar, combining);
    }

    if (fields[5].Length > 0 && fields[5][0] != '<')
    {
        mappings.Add(scalar, Sequence(fields[5]));
    }
}

foreach (var fields in Rows("CaseFolding.txt", "9C772627C6EE77EEA6A17B42927B8EE28CA05DC65D6A511062104BAAF3D12294"))
{
    if (fields[1] is "C" or "F")
    {
        mappings[Hex(fields[0])] = Sequence(fields[2]);
    }
}

foreach (var fields in Rows("DerivedCoreProperties.txt", "A6EB7A8671FB532FBD88C37FD7B20B5B2E7DBFC8B121F74C14ABE2947DB0DA68"))
{
    if (fields[1] == "Default_Ignorable_Code_Point")
    {
        var range = fields[0].Split("..");
        var first = Hex(range[0]);
        ignored.Add(first, Hex(range[^1]) - first);
    }
}

// One sorted index. Each row has a scalar, a byte offset, a byte length and
// the canonical combining class. Length 255 marks an ignorable range, with
// the inclusive end relative to the scalar in place of the offset.
var keys = mappings.Keys.Concat(classes.Keys).Concat(ignored.Keys).Distinct().Order().ToArray();
using var table = new MemoryStream();
using var writer = new BinaryWriter(table);
using var payload = new MemoryStream();
writer.Write(checked((ushort)keys.Length));
var last = -1;
foreach (var scalar in keys)
{
    if (scalar <= last)
    {
        throw new InvalidDataException("Overlapping Unicode records.");
    }

    last = scalar;
    writer.Write(scalar);
    if (ignored.TryGetValue(scalar, out var distance))
    {
        last += distance;
        writer.Write(checked((ushort)distance));
        writer.Write(byte.MaxValue);
    }
    else
    {
        var offset = payload.Length;
        if (mappings.ContainsKey(scalar))
        {
            Expand(scalar);
        }

        var length = payload.Length - offset;
        if (length > 3 * new Rune(scalar).Utf8SequenceLength)
        {
            throw new InvalidDataException("Expansion exceeds the codec bound.");
        }

        writer.Write(checked((ushort)offset));
        writer.Write((byte)length);
    }

    writer.Write(classes.GetValueOrDefault(scalar));
}

payload.WriteTo(table);
File.WriteAllBytes(args[1], table.ToArray());

void Expand(int scalar)
{
    if (mappings.TryGetValue(scalar, out var expansion))
    {
        foreach (var part in expansion)
        {
            Expand(part);
        }
    }
    else
    {
        payload.Write(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(scalar)));
    }
}

IEnumerable<string[]> Rows(string file, string expected)
{
    var bytes = File.ReadAllBytes(Path.Combine(args[0], file));
    if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
    {
        throw new InvalidDataException($"Unexpected Unicode 12.1 data in {file}");
    }

    using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
    while (reader.ReadLine() is string line)
    {
        var record = line.Split('#')[0].Trim();
        if (record.Length != 0)
        {
            yield return record.Split(';', StringSplitOptions.TrimEntries);
        }
    }
}

static int Hex(string text) => Convert.ToInt32(text, 16);

static int[] Sequence(string text) => text.Split(' ').Select(Hex).ToArray();