using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CompareIlVerifyDiagnostics;

internal static class Program
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static int Main(string[] args)
    {
        try
        {
            if (args is not ["baseline" or "generate", var results, var managed, var framework, var rid,
                var verifier, var sdk, var revision, var baselinePath])
            {
                throw new ArgumentException("Expected mode, results, managed directory, TFM, RID, verifier, SDK, revision and baseline path.");
            }

            var assemblies = File.ReadAllLines(Path.Combine(results, "library-projects.txt"))
                .Select(path => Path.GetFileNameWithoutExtension(path)).Order(StringComparer.Ordinal).ToArray();
            var findings = Diagnostics.Read(results, managed, assemblies);
            var current = new Inventory(1, framework, rid, verifier, sdk, revision, assemblies, findings);
            current.ValidateAgainst(current);

            void Save<T>(string file, T value) =>
                File.WriteAllText(Path.Combine(results, file), JsonSerializer.Serialize(value, Options) + "\n");

            Save("diagnostics.json", findings);
            Save("candidate-baseline.json", current);
            var total = findings.Sum(item => item.Offsets.Length);
            var summary = new StringBuilder();
            summary.AppendLine($"### ILVerify {framework} / {rid}");
            summary.AppendLine();
            summary.AppendLine($"SDK {sdk}, verifier {verifier}, {assemblies.Length} assemblies, {total} diagnostics.");
            var exitCode = 0;
            if (args[0] == "baseline")
            {
                var baseline = JsonSerializer.Deserialize<Inventory>(File.ReadAllText(baselinePath), Options)
                    ?? throw new InvalidDataException("Empty baseline.");
                baseline.ValidateAgainst(current);
                var comparison = new Comparison(baseline.Diagnostics, findings);
                Save("new-diagnostics.json", comparison.Added);
                Save("resolved-diagnostics.json", comparison.Resolved);
                Save("changed-offsets.json", comparison.Moved);

                summary.AppendLine();
                summary.AppendLine($"Baseline {baseline.SourceRevision} ({baseline.Diagnostics.Sum(item => item.Offsets.Length)} diagnostics).");
                if (sdk != baseline.SdkVersion)
                {
                    summary.AppendLine($"SDK changed from {baseline.SdkVersion} to {sdk}.");
                }

                summary.AppendLine();
                summary.AppendLine($"**New {comparison.Added.Sum(item => item.Offsets.Length)}** · " +
                    $"Resolved {comparison.Resolved.Sum(item => item.Offsets.Length)} · " +
                    $"Changed offsets {comparison.Moved.Sum(item => item.Current.Offsets.Length)}");
                foreach (var item in comparison.Added)
                {
                    summary.AppendLine();
                    summary.AppendLine($"    + {item.Assembly} [{item.Code}] {item.Method} {string.Join(", ", item.Offsets)} {item.Detail}");
                }

                if (comparison.Added.Count != 0)
                {
                    exitCode = 1;
                }
            }
            else
            {
                summary.AppendLine("Candidate generated for manual review. No comparison performed.");
            }

            File.WriteAllText(Path.Combine(results, "summary.md"), summary.ToString());
            Console.Write(summary);
            return exitCode;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"ILVerify comparison failed: {ex.Message}");
            return 2;
        }
    }
}
