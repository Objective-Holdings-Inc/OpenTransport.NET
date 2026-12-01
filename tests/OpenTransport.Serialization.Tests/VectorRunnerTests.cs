using System;
using System.Collections.Generic;
using System.Linq;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The shared conformance vectors (design lock D2): every case of every numeric file is run against the codecs.
/// The cases a codec cannot run are counted as out-of-scope or pending-owner and printed, never passed.
/// </summary>
internal sealed class VectorRunnerTests
{
    private static readonly Lazy<(string Spec, Dictionary<string, FileReport> Files)> _run = new(
        RunAll
    );

    [Test]
    public void IeeeJsonPasses() => AssertNoFailures("ieee.json");

    [Test]
    public void DecimalJsonPasses() => AssertNoFailures("decimal.json");

    [Test]
    public void JsonNumbersJsonPasses() => AssertNoFailures("json-numbers.json");

    [Test]
    public void DecimalArithJsonPasses() => AssertNoFailures("decimal-arith.json");

    /// <summary>Guard of design lock D4: the decimal vectors of every file.</summary>
    [Test]
    public void EveryDecimalVectorPasses()
    {
        var failures = _run
            .Value.Files.Values.SelectMany(f =>
                f.Failures.Where(m => m.StartsWith("decimal", StringComparison.Ordinal))
            )
            .ToList();
        Expect.That(failures.Count == 0, Describe(failures));
    }

    /// <summary>Guard of design lock D2: no case of any file fails.</summary>
    [Test]
    public void EveryVectorPasses()
    {
        var failures = _run.Value.Files.Values.SelectMany(f => f.Failures).ToList();
        Console.WriteLine($"spec repository: {_run.Value.Spec}");
        foreach (var report in _run.Value.Files.Values)
        {
            Console.WriteLine(report.Summary());
        }

        Expect.That(failures.Count == 0, Describe(failures));
    }

    /// <summary>A numeric file may not skip a case.</summary>
    [Test]
    public void NumericFilesHaveNoSkippedCase()
    {
        foreach (
            var name in new[]
            {
                "ieee.json",
                "decimal.json",
                "json-numbers.json",
                "decimal-arith.json",
            }
        )
        {
            var report = _run.Value.Files[name];
            Expect.That(report.OutOfScope == 0, $"{name} has out-of-scope cases");
            Expect.That(report.Pending == 0, $"{name} has pending-owner cases");
            Expect.That(report.Passed == report.Total, $"{name} has cases that did not pass");
        }
    }

    /// <summary>Every case of wire.json runs: booleans, strings, bytes, uuids, dates and times, lists, maps and nullables.</summary>
    [Test]
    public void WireJsonRunsEveryCase()
    {
        var report = _run.Value.Files["wire.json"];
        Console.WriteLine(report.Summary());
        Expect.That(report.Failures.Count == 0, Describe(report.Failures));
        Expect.That(report.OutOfScope == 0, "wire.json has out-of-scope cases");
        Expect.That(report.Pending == 0, "wire.json has pending-owner cases");
        Expect.That(report.Passed == report.Total, "wire.json has cases that did not pass");
    }

    /// <summary>
    /// The depth vectors that nest typed lists and maps (OT-WIRE-600 to OT-WIRE-604) all run: the 64th level is
    /// written and read back, the 65th is refused by the writer with <c>depth</c> on both wires.
    /// </summary>
    [Test]
    public void TheTypedDepthVectorsRun()
    {
        var report = _run.Value.Files["wire.json"];
        foreach (
            var id in new[]
            {
                "list.golden.depth-64",
                "list.golden.depth-64-typed-arrays",
                "map.golden.depth-64-typed-objects",
                "list.write-refuse.depth-65-arrays-in-json-tree",
                "list.write-refuse.depth-65-typed-arrays",
                "list.write-refuse.depth-65-typed-arrays-first-mixed",
                "map.write-refuse.depth-65-typed-objects",
                "map.write-refuse.depth-65-typed-objects-first-mixed",
                "map.write-refuse.depth-65-objects-in-json-tree",
            }
        )
        {
            Expect.That(report.PassedIds.Contains(id), $"{id} did not pass");
        }
    }

    /// <summary>
    /// The fewest cases each file holds (the spec's counts when this slice was briefed; the spec has grown since and every added case passes too), so that a vector file that
    /// shrinks, or a runner that skips cases, cannot go unnoticed; every case of every one of these files passes.
    /// </summary>
    [Test]
    public void EveryFileRunsItsCountedCases()
    {
        var expected = new Dictionary<string, int>
        {
            ["ieee.json"] = 265,
            ["decimal.json"] = 180,
            ["json-numbers.json"] = 167,
            ["decimal-arith.json"] = 114,
            ["wire.json"] = 269,
        };
        foreach (var (name, count) in expected)
        {
            var report = _run.Value.Files[name];
            Expect.That(
                report.Total >= count,
                $"{name} holds {report.Total} cases, expected {count}"
            );
            Expect.That(
                report.Passed == report.Total,
                $"{name} passed {report.Passed} of {report.Total}"
            );
        }
    }

    /// <summary>
    /// objects.json holds the objects, unions and <c>json</c> trees of a later slice; only the cases whose slot is a
    /// scalar, an enum or flags against a declared set, or a nullable of one, run here. Nothing may fail, and every
    /// other case is counted, not passed.
    /// </summary>
    [Test]
    public void ObjectsJsonRunsOnlyTheScalarSlots()
    {
        var report = _run.Value.Files["objects.json"];
        Console.WriteLine(report.Summary());
        Expect.That(report.Failures.Count == 0, Describe(report.Failures));
        Expect.That(
            report.OutOfScope + report.Pending + report.Passed == report.Total,
            "objects.json has a case with no outcome"
        );
        Expect.That(
            report.ByKind["enum"].Passed == 7
                && report.ByKind["flags"].Passed == 6
                && report.ByKind["nullable"].Passed == 6,
            "the enum, flags and nullable-scalar cases of objects.json did not all pass"
        );
    }

    private static void AssertNoFailures(string name)
    {
        var report = _run.Value.Files[name];
        Console.WriteLine(report.Summary());
        Expect.That(report.Failures.Count == 0, Describe(report.Failures));
    }

    private static string Describe(List<string> failures) =>
        failures.Count == 0
            ? "no failures"
            : $"{failures.Count} vectors failed:\n{string.Join("\n", failures)}";

    private static (string, Dictionary<string, FileReport>) RunAll()
    {
        var spec = SpecLocator.Find();
        var files = new Dictionary<string, FileReport>();
        foreach (var name in VectorRunner.FILES)
        {
            using var file = VectorFile.Load(spec, name);
            files[name] = VectorRunner.Run(file);
        }

        return (spec, files);
    }
}
