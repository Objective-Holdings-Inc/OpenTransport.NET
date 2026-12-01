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

    /// <summary>A numeric file may not skip a case: out-of-scope is only for the kinds of the later slices.</summary>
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

    /// <summary>The kinds of the later slices (booleans, strings, bytes, ids, dates, collections, objects) are counted, not run.</summary>
    [Test]
    public void LaterSliceFilesAreReportedOutOfScope()
    {
        foreach (var name in new[] { "wire.json", "objects.json" })
        {
            var report = _run.Value.Files[name];
            Expect.That(report.Failures.Count == 0, "");
            Expect.That(report.Passed == 0, "");
            Expect.That(
                report.OutOfScope + report.Pending == report.Total,
                $"{name} cases are neither out-of-scope nor pending-owner"
            );
        }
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
