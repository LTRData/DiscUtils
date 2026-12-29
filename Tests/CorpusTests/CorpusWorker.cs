using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CorpusTests;

/// <summary>What the parent tells the child on its standard input.</summary>
/// <param name="Idle">How long the reader may go without getting on.</param>
/// <param name="Total">How long the child may read. The parent kills it before that, if there still is one.</param>
/// <param name="Skip">The operations that ended an earlier child.</param>
internal sealed record WorkerOrder(TimeSpan Idle, TimeSpan Total, IReadOnlyList<ReadEvent> Skip)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Diagnostics { get; init; }
}

/// <summary>
/// The child process that reads one fixture, so that a reader that hangs or dies costs an object and not the test run. It writes to its
/// standard output, line by line: <c>@</c> with each operation before it runs, a JSON object for the volume and for each object,
/// <c>!</c> with an event, <c>?</c> with diagnostic evidence, and at the end <c># done</c>. It judges nothing.
/// </summary>
public static class CorpusWorker
{
    internal const string Switch = "--corpus-worker";

    /// <summary>The exit code after a hang.</summary>
    internal const int Hung = 3;

    /// <summary>The exit code when the time was up.</summary>
    internal const int TimedOut = 5;

    /// <summary>The exit code when the test itself failed, and not the reader.</summary>
    internal const int Failed = 4;

    /// <summary>Runs a fixture worker or an explicit post-run baseline command from the adapter entry point.</summary>
    public static int Run(string[] args, Assembly tests)
    {
        if (tests == Assembly.GetEntryAssembly() && args is ["--check-baseline" or "--promote-baseline", ..])
        {
            return BaselinePromotion.Run(args, tests);
        }

        if (args is not [Switch, var formatName, var fixtureName])
        {
            Console.Error.WriteLine($"This is a test assembly: run it with dotnet test. (Its tests start it as {Switch} <format> <fixture>.)");
            return Failed;
        }

        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        try
        {
            NoCrashDialogs();
            var order = HalfPairs.FromJson<WorkerOrder>(Console.In.ReadToEnd());
            var format = tests.GetTypes()
                .Where(type => type is { IsAbstract: false, IsGenericTypeDefinition: false } && type.IsAssignableTo(typeof(ICorpusFormat)))
                .Select(type => (ICorpusFormat)Activator.CreateInstance(type)!)
                .Single(f => f.Name == formatName);
            Console.SetOut(TextWriter.Null);
            Read(format, CorpusSet.Locate(formatName)!.Load(fixtureName), order.Skip, output, into => Watch(into, order), order.Diagnostics);
            return 0;
        }
        catch (Exception e)
        {
            var fault = e.Data[nameof(FailureEvidence)] as FailureEvidence ?? FailureEvidence.From(e, "worker-setup", "setup", Observation.VolumePath);
            output.Write($"# fault {HalfPairs.ToJson(fault)}\t\n");
            Console.Error.WriteLine(e);
            return Failed;
        }
    }

    internal static void Read(ICorpusFormat format, Fixture fixture, IReadOnlyList<ReadEvent> skip, TextWriter output, Action<Observation>? watch = null, bool diagnostics = false)
    {
        Observation? into = null;
        try
        {
            into = new(format, fixture, skip, output) { Phase = "disk-setup", Diagnostics = diagnostics ? new() : null };
            using (var disks = FixtureDisks.Open(fixture.Images, file => new FixtureInput(fixture.Set.OpenFile(file), into)))
            {
                watch?.Invoke(into);
                into.Phase = "adapter";
                format.Read(fixture, disks, into);
                into.Phase = "output";
                into.WriteCurrent();
                into.Phase = "disk-disposal";
            }

            // A cleanup failure must leave the transcript unfinished.
            if (into.Diagnostics is { } totals)
            {
                into.Write(OperationDiagnostics.Prefix + HalfPairs.ToJson(totals));
            }

            if (into.Failures.Counts.Count != 0)
            {
                into.Write("# failures " + HalfPairs.ToJson(into.Failures.Counts));
            }

            into.Write(Observation.Done);
        }
        catch (Exception e)
        {
            e.Data[nameof(FailureEvidence)] = FailureEvidence.From(e, into?.Phase ?? "reference",
                into?.Place.Operation ?? "setup", into?.Place.Path ?? Observation.VolumePath);
            if (into is not null)
            {
                e.Data[nameof(FailureLog)] = into.Failures;
            }

            throw;
        }
    }

    /// <summary>Windows can show a dialog when a process dies, which then waits for a click.</summary>
    private static void NoCrashDialogs()
    {
        if (OperatingSystem.IsWindows())
        {
            const uint failCriticalErrors = 1, noFaultBox = 2, noOpenFileBox = 0x8000;
            SetErrorMode(failCriticalErrors | noFaultBox | noOpenFileBox);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    private static void Watch(Observation into, WorkerOrder order)
    {
        // Reading the listing took its own time.
        into.Progress();
        var start = Environment.TickCount64;
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(100);
                var now = Environment.TickCount64;
                if (now - into.LastProgress > order.Idle.TotalMilliseconds)
                {
                    Environment.Exit(Hung);
                }

                if (now - start > order.Total.TotalMilliseconds)
                {
                    Environment.Exit(TimedOut);
                }
            }
        })
        { IsBackground = true, Name = "watchdog" }.Start();
    }
}
