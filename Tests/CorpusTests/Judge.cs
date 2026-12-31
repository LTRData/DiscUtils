using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CorpusTests;

/// <summary>What a reader did with a case.</summary>
public enum Verdict
{
    /// <summary>As the fixture says.</summary>
    Right,

    /// <summary>Another answer than the fixture says.</summary>
    Wrong,

    /// <summary>The reader did not get on.</summary>
    Hang,

    /// <summary>The reader ended the process.</summary>
    Crash,

    /// <summary>The reader did not come to it.</summary>
    NotTested,
}

/// <summary>What a reader did with one case of a fixture.</summary>
/// <param name="Case">The case's ID, or <see cref="Judge.NoCase" />.</param>
/// <param name="Verdict">The verdict.</param>
/// <param name="Kinds">Sorted: the fields that differ, and missing, extra, count, errors, open, hang, crash, timeout, loop, memory.</param>
/// <param name="Answer">"strict" or "lenient", where the case has both answers: the one that the reader was held to.</param>
/// <param name="Differences">Where the reader differs from the right answer.</param>
public sealed record CaseVerdict(string Case, Verdict Verdict, IReadOnlyList<string> Kinds, string? Answer, IReadOnlyList<Guide.Wrong> Differences)
{
    /// <summary>Whether it is nothing to list as a known failure.</summary>
    public bool IsFine => Verdict is Verdict.Right or Verdict.NotTested;

    /// <summary>The verdict as the reports and the list of known failures have it.</summary>
    public string VerdictText => TextOf(Verdict);

    /// <summary>The kinds, separated by commas.</summary>
    public string KindsText => string.Join(',', Kinds);

    internal static string TextOf(Verdict verdict) => verdict == Verdict.NotTested ? "not-tested" : verdict.ToString().ToLowerInvariant();
}

/// <summary>What a reader did with a fixture.</summary>
/// <param name="Fixture">The fixture.</param>
/// <param name="Opened">Whether the reader opened the volume.</param>
/// <param name="OpenError">Why the reader refused the volume.</param>
/// <param name="Cases">A verdict for each case, and one for the differences that no case is about.</param>
/// <param name="Events">Hangs, crashes, timeouts, loops and memory.</param>
/// <param name="Attempts">How many child processes it took to read it.</param>
public sealed record FixtureResult(Fixture Fixture, bool Opened, string? OpenError, IReadOnlyList<CaseVerdict> Cases, IReadOnlyList<ReadEvent> Events, int Attempts)
{
    private const int DifferencesShown = 10;

    /// <summary>Fails when a case is worse, better or other than the list of known failures says.</summary>
    public void AssertMatchesBaseline(Baseline baseline)
    {
        var changes = baseline.Compare(this);
        Xunit.Assert.True(changes.Count == 0, Describe(changes));
    }

    private string Describe(IReadOnlyList<Baseline.Change> changes)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{Fixture.Name}: {changes.Count} {(changes.Count == 1 ? "case differs" : "cases differ")} from {Baseline.FileName}\n"));
        if (OpenError is not null)
        {
            text.Append($"the reader did not open it: {OpenError}\n");
        }

        foreach (var change in changes)
        {
            var known = Fixture.Cases.FirstOrDefault(c => c.Id == change.Case);
            text.Append($"{change.Case}  {change.Now}   baseline: {change.Before}");
            if (known is not null)
            {
                text.Append($"   expected: {known.ResultText}   proven: {(known.Proven ? "yes" : "no")}");
            }

            text.Append('\n');
            if (known?.Mistake is { } mistake)
            {
                text.Append($"  the disk shows: {mistake}\n");
            }

            var differences = Cases.FirstOrDefault(c => c.Case == change.Case)?.Differences ?? [];
            foreach (var difference in differences.Take(DifferencesShown))
            {
                text.Append($"  {difference.Path}: {difference.What}\n");
            }

            if (differences.Count > DifferencesShown)
            {
                text.Append($"  (the first {DifferencesShown} of {differences.Count}; DISCUTILS_CORPUS_REPORT gives all)\n");
            }
        }

        foreach (var happened in Events)
        {
            text.Append($"{happened.Kind} in {happened.Operation} {happened.Path}: {happened.What}\n");
        }

        return HalfPairs.Escape(text.Append($"readme: {Fixture.ReadmePath}\n").ToString());
    }
}

/// <summary>Turns a reader's answer into a verdict for each case.</summary>
internal static partial class Judge
{
    /// <summary>Stands for a case where a difference is in none: a disk can hold more than its cases are about.</summary>
    public const string NoCase = "-";

    /// <summary>The kind of an event where the time was up while the reader still got on. That is no fault of it.</summary>
    internal const string Timeout = "timeout";

    private static readonly string[] TimeFields = ["mtime", "atime", "ctime", "btime"];

    public static string PathOf(JsonObject line) => Guide.Str(line["path"]);

    public static FixtureResult Of(ICorpusFormat format, Fixture fixture, Answer answer) =>
        Evaluate(format, fixture, answer, null);

    internal static FixtureResult Evaluate(ICorpusFormat format, Fixture fixture, Answer answer, FixtureDiagnostics? diagnostics)
    {
        var gaps = format.GapsOf(fixture);
        if (diagnostics is not null)
        {
            diagnostics.Gaps = gaps;
        }

        var (expect, listing, hidden, unseen) = Prepare(format, gaps, fixture.Expect, fixture.ReadListing());
        var corrected = Guide.Corrected(expect, listing);
        var refused = !answer.Opened || format.EmptyMeansRefused && answer.IsComplete && answer.Lines.Count == 1
            && (fixture.Open == ExpectOpen.Refuses || corrected.Count > 1);
        var openError = answer.OpenError ?? (refused ? "it gives no object" : null);

        if (diagnostics is not null)
        {
            diagnostics.HiddenPaths = hidden.Count;
            diagnostics.UnseenCases = unseen.Count;
            diagnostics.ReferenceRows = corrected.Count - 1;
            diagnostics.ReferenceLimitRows = corrected.Skip(1).Count(line => line["errors"] is not null && Guide.MayFail(line).Limit);
            diagnostics.EffectiveOpen = !refused;
        }

        FixtureResult Result(IEnumerable<CaseVerdict> verdicts) => new(fixture, !refused, openError, [.. verdicts], answer.Events, answer.Attempts);

        if (!format.CanAsk(fixture) && !answer.Events.Any(e => e.Kind is "hang" or "crash" or "memory"))
        {
            return Result(fixture.Cases.Select(c => new CaseVerdict(c.Id, Verdict.NotTested, [], null, [])));
        }

        // A reader that hangs or dies while it opens the volume has no answer at all. That is never the refusal that is asked for.
        if (answer.Events.FirstOrDefault(e => e.Operation == Observation.Mount) is { } end)
        {
            return Result(fixture.Cases.Select(c => c.Id).DefaultIfEmpty(NoCase).Select(id => new CaseVerdict(id, VerdictOf([end], []), [end.Kind], null, [])));
        }

        IReadOnlyList<JsonObject> mine = answer.Lines.Count > 0
            ? [answer.Lines[0].DeepClone().AsObject(), .. answer.Lines.Skip(1).Where(line => !hidden.Contains(PathOf(line)))]
            : [new() { ["volume"] = new JsonObject() }];
        LeaveOut(gaps, mine[0]["volume"]!.AsObject(), Observation.VolumePath);
        foreach (var line in mine.Skip(1))
        {
            LeaveOut(gaps, line, PathOf(line));
        }

        var check = Guide.Check(expect, listing, refused ? null : mine);

        // What stands for an object where the reader hung or died is no answer to compare. Objects it did not come to are not missing: those
        // below such a folder or one with an error that is wrong, and all that are left when the reading ended there.
        var ended = answer.Events.Where(e => e.Kind is "hang" or "crash" or Timeout).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        var closed = check.Wrong.Where(w => w.Field == "errors").Select(w => w.Path).Concat(ended).ToHashSet(StringComparer.Ordinal);
        var read = mine.Skip(1).Select(PathOf).ToHashSet(StringComparer.Ordinal);
        var unread = refused ? [] : corrected.Skip(1).Select(PathOf)
            .Where(path => !read.Contains(path) && (!answer.IsComplete || Guide.HasAncestor(closed, path)))
            .ToHashSet(StringComparer.Ordinal);

        // The same path may have several observations. Index only actual errors, and only
        // if a surviving difference needs diagnostics. Keep observation order within a path.
        ILookup<string, JsonObject>? errors = null;
        string ErrorsOf(string path)
        {
            errors ??= mine.Skip(1).Where(line => line["errors"] is JsonObject).ToLookup(PathOf, StringComparer.Ordinal);
            if (errors.Count == 0)
            {
                return string.Empty;
            }

            return string.Concat(errors[path].SelectMany(line => line["errors"]!.AsObject())
                .Select(error => $"; {error.Key}: {error.Value}").Distinct(StringComparer.Ordinal));
        }

        var differences = check.Wrong.Where(w => !ended.Contains(w.Path) && (KindOf(w) != "missing" || !unread.Contains(w.Path)))
            .Select(w => w.Field == "errors" ? w with { What = w.What + ErrorsOf(w.Path) } : w)
            .ToList();

        if (diagnostics is not null)
        {
            diagnostics.VisibleRows = mine.Count - 1;
            diagnostics.HiddenActualRows = Math.Max(0, answer.Lines.Count - mine.Count);
            diagnostics.DistinctPaths = read.Count;
            diagnostics.UnreadPaths = unread.Count;
            diagnostics.BlockedPaths = answer.IsComplete ? unread.Count : unread.Count(path => Guide.HasAncestor(closed, path));
            diagnostics.EndedPaths = ended.Count;
            diagnostics.SuppressedDifferences = check.Wrong.Count - differences.Count;
        }

        var entries = expect["cases"]!.AsArray();
        var events = answer.Events.Select(e => (Event: e, Owners: Guide.Owners(entries, e.Path))).ToList();
        var verdicts = new List<CaseVerdict>();
        foreach (var known in fixture.Cases)
        {
            var own = differences.Where(w => w.Cases.Contains(known.Id)).ToList();
            var happened = events.Where(e => e.Owners.Contains(known.Id)).Select(e => e.Event).ToList();
            var aside = format.Beside(fixture, known, refused ? null : answer.Lines.Count > 0 ? answer.Lines[0]["volume"]!.AsObject() : []);
            if (aside is { Field: { } field })
            {
                own.Add(new([known.Id], Observation.VolumePath, field, aside.What));
            }

            var verdict = VerdictOf(happened, own);
            var refusal = refused && fixture.Open == ExpectOpen.Refuses && known.Result != CaseResult.Refuses;
            var hiddenOnly = unseen.Contains(known.Id);
            var affected = (diagnostics is not null || !refusal && !hiddenOnly) &&
                (known.WholeVolume ? unread.Count > 0 : unread.Any(path => known.Paths.Any(p => Guide.Covers(p, path))));
            var isOpen = aside is { Field: null } || refusal || hiddenOnly || affected && (!known.WholeVolume || !answer.IsComplete);
            if (diagnostics is not null)
            {
                var blocked = affected && (answer.IsComplete || diagnostics.BlockedPaths > 0 && (known.WholeVolume ||
                    unread.Any(path => known.Paths.Any(p => Guide.Covers(p, path)) && Guide.HasAncestor(closed, path))));
                diagnostics.Coverage[known.Id] = new(refusal, hiddenOnly, affected, blocked, !answer.IsComplete);
            }

            if (verdict == Verdict.Right && isOpen)
            {
                verdict = Verdict.NotTested;
            }

            var held = !known.HasLenient || known.IsBootFault || verdict == Verdict.NotTested ? null : check.Lenient.Contains(known.Id) ? "lenient" : "strict";
            verdicts.Add(new(known.Id, verdict, KindsOf(happened, own), held, own));
        }

        var others = differences.Where(w => w.Cases.Count == 0).ToList();
        var othersHappened = events.Where(e => e.Owners.Count == 0).Select(e => e.Event).ToList();
        if (others.Count + othersHappened.Count > 0 || fixture.Cases.Count == 0)
        {
            verdicts.Add(new(NoCase, VerdictOf(othersHappened, others), KindsOf(othersHappened, others), null, others));
        }

        return Result(verdicts);
    }

    /// <summary>
    /// The block and the listing as a reader of this format can answer them: without the objects that its API does not give, and with the
    /// times cut to what it can hold. Hidden: those objects, which count neither way when the reader gives them after all. Unseen: the cases
    /// that are about such objects alone.
    /// </summary>
    public static (JsonObject Expect, List<JsonObject> Listing, IReadOnlySet<string> Hidden, IReadOnlySet<string> Unseen) Prepare(
        ICorpusFormat format, IReadOnlyList<Gap> gaps, JsonObject expect, IReadOnlyList<JsonObject> listing)
    {
        expect = expect.DeepClone().AsObject();
        var changes = ChangesOf(expect).ToList();
        var known = listing.Skip(1).GroupBy(PathOf).ToDictionary(g => g.Key, g => g.First());
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        bool CanSee(JsonObject line)
        {
            var can = format.CanSee(line);
            (can ? seen : hidden).Add(PathOf(line));
            return can;
        }

        // What an object is can be known only from the corrections, where Linux does not say it.
        var corrections = changes.Where(c => c.List == expect["right"] && c.Change["field"] is not null && !c.Change.ContainsKey("nth"))
            .ToLookup(c => PathOf(c.Change), c => c.Change);
        var lines = listing.Skip(1).Where(line => CanSee(Corrected(line, corrections[PathOf(line)]))).ToList();
        foreach (var (list, change) in changes)
        {
            if (change["line"] is JsonObject line)
            {
                // The line of a change can be a part of one, and the listing has the rest.
                var whole = known.TryGetValue(PathOf(change), out var listed) ? listed.DeepClone().AsObject() : [];
                foreach (var (field, value) in line)
                {
                    whole[field] = value?.DeepClone();
                }

                whole["path"] = PathOf(change);
                if (CanSee(whole))
                {
                    CutTimes(gaps, line);
                }
                else
                {
                    list.Remove(change);
                }
            }
            else if (change["field"] is { } name && TimeFields.Contains(Guide.Str(name)))
            {
                change["value"] = Cut(gaps, Guide.Str(name), change["value"])?.DeepClone();
            }
        }

        foreach (var line in lines)
        {
            CutTimes(gaps, line);
        }

        bool Only(JsonObject entry) => entry["paths"] is JsonArray { Count: > 0 } paths
            && paths.Select(Guide.Str).ToList() is var own
            && hidden.Any(path => own.Any(p => Guide.Covers(p, path)))
            && !seen.Any(path => own.Any(p => Guide.Covers(p, path)));

        var unseen = expect["cases"]!.AsArray().Select(e => e!.AsObject()).Where(Only).Select(e => Guide.Str(e["id"])).ToHashSet(StringComparer.Ordinal);
        hidden.ExceptWith(seen);
        return (expect, [listing[0], .. lines], hidden, unseen);
    }

    private static JsonObject Corrected(JsonObject line, IEnumerable<JsonObject> corrections)
    {
        foreach (var correction in corrections)
        {
            line = line.DeepClone().AsObject();
            line[Guide.Str(correction["field"])] = correction["value"]?.DeepClone();
        }

        return line;
    }

    private static IEnumerable<(JsonArray List, JsonObject Change)> ChangesOf(JsonObject expect) =>
        expect["cases"]!.AsArray().Select(entry => entry!["lenient"]).Prepend(expect["right"])
            .OfType<JsonArray>()
            .SelectMany(list => list.Select(change => (list, change!.AsObject())));

    /// <summary>Takes the fields of the gaps from a line of the reader.</summary>
    private static void LeaveOut(IReadOnlyList<Gap> gaps, JsonObject line, string path)
    {
        foreach (var gap in gaps.Where(gap => gap.Precision is null && (gap.Path is null || gap.Path == path)))
        {
            line.Remove(gap.Field);
        }

        CutTimes(gaps, line);
    }

    private static void CutTimes(IReadOnlyList<Gap> gaps, JsonObject line)
    {
        foreach (var field in TimeFields)
        {
            if (line[field] is { } time)
            {
                line[field] = Cut(gaps, field, time)?.DeepClone();
            }
        }
    }

    /// <summary>A time without the digits that the reader cannot give. A DateTime holds seven.</summary>
    private static JsonNode? Cut(IReadOnlyList<Gap> gaps, string field, JsonNode? time)
    {
        if (time is null)
        {
            return null;
        }

        var text = Guide.Str(time);
        var match = WholeTime().Match(text);
        string seconds;
        long ticks;
        if (match.Success)
        {
            seconds = match.Groups[1].Value;
            ticks = long.Parse(match.Groups[2].Value[..7], CultureInfo.InvariantCulture);
        }
        else
        {
            // View schema 3 allows a driver to report an unnormalized nanosecond count.
            // Ten digits add whole seconds before the reader's precision is applied.
            const string pattern = "yyyy-MM-dd'T'HH:mm:ss";
            if (text.Length != 31 || text[19] != '.' || text[30] != 'Z'
                || !long.TryParse(text.AsSpan(20, 10), NumberStyles.None, CultureInfo.InvariantCulture, out var nanos)
                || nanos < 1_000_000_000
                || !DateTime.TryParseExact(text.AsSpan(0, 19), pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return time;
            }

            var carry = (nanos / 1_000_000_000) * TimeSpan.TicksPerSecond;
            if (date.Ticks > DateTime.MaxValue.Ticks - carry)
            {
                return time;
            }

            seconds = date.AddTicks(carry).ToString(pattern, CultureInfo.InvariantCulture);
            ticks = (nanos % 1_000_000_000) / 100;
        }

        var precision = gaps.FirstOrDefault(gap => gap.Field == field)?.Precision ?? TimeSpan.FromTicks(1);
        return string.Create(CultureInfo.InvariantCulture, $"{seconds}.{ticks - ticks % precision.Ticks:D7}00Z");
    }

    [GeneratedRegex(@"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)\.(\d{9})Z$")]
    private static partial Regex WholeTime();

    private static Verdict VerdictOf(IReadOnlyList<ReadEvent> events, IReadOnlyList<Guide.Wrong> differences) =>
        events.Any(e => e.Kind == "hang") ? Verdict.Hang
        : events.Any(e => e.Kind == "crash") ? Verdict.Crash
        : differences.Count > 0 || events.Any(e => e.Kind != Timeout) ? Verdict.Wrong
        : events.Count > 0 ? Verdict.NotTested
        : Verdict.Right;

    private static List<string> KindsOf(IEnumerable<ReadEvent> events, IEnumerable<Guide.Wrong> differences) =>
        [.. events.Select(e => e.Kind).Concat(differences.Select(KindOf)).Distinct().Order(StringComparer.Ordinal)];

    private static string KindOf(Guide.Wrong wrong) =>
        wrong.Field is { } field ? field
        : wrong.What.StartsWith("there, ", StringComparison.Ordinal) ? "extra"
        : wrong.What.StartsWith("there 0 times", StringComparison.Ordinal) ? "missing"
        : wrong.What.StartsWith("there ", StringComparison.Ordinal) ? "count"
        : "open";
}
