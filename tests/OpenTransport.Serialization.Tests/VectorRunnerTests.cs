// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The shared conformance vectors (design lock D2): every case of every numeric file is run against the codecs.
/// A case a codec cannot run is counted as out-of-scope or pending-owner and printed, never passed; every file of
/// the pinned spec runs whole, on both wires, so those two counts are asserted to be zero.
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
    /// The number of cases each file of the pinned spec holds, so that a vector file that shrinks or grows, or a runner
    /// that skips cases, cannot go unnoticed; every case of every one of these files passes (no pending-owner, no
    /// out-of-scope, no failure).
    /// </summary>
    [Test]
    public void EveryFileRunsItsCountedCases()
    {
        var expected = new Dictionary<string, int>
        {
            ["ieee.json"] = 488,
            ["decimal.json"] = 180,
            ["json-numbers.json"] = 170,
            // 117 with the System.Decimal amendment (P81): three fixed96 conversion cases; 118 at spec 91583a7.
            ["decimal-arith.json"] = 118,
            ["wire.json"] = 683,
            // 295 at spec 5d4fdcb (work package V1: 109 flags cases, 3 new fixture types); 192 at spec 2d81d3a.
            ["objects.json"] = 295,
        };
        foreach (var (name, count) in expected)
        {
            var report = _run.Value.Files[name];
            Expect.That(
                report.Total == count,
                $"{name} holds {report.Total} cases, expected {count}"
            );
            Expect.That(report.Pending == 0, $"{name} has pending-owner cases");
            Expect.That(report.OutOfScope == 0, $"{name} has out-of-scope cases");
            Expect.That(
                report.Passed == report.Total,
                $"{name} passed {report.Passed} of {report.Total}"
            );
        }
    }

    /// <summary>
    /// objects.json: every one of its cases runs on both wires, the MessagePack positional arrays of objects and unions
    /// and the <c>json</c> trees included (design lock D19); none is pending-owner, none is out of scope, none fails.
    /// </summary>
    [Test]
    public void ObjectsJsonRunsEveryCaseOnBothWires()
    {
        var report = _run.Value.Files["objects.json"];
        Console.WriteLine(report.Summary());
        Expect.That(report.Failures.Count == 0, Describe(report.Failures));
        Expect.That(report.OutOfScope == 0, "objects.json has out-of-scope cases");
        Expect.That(report.Pending == 0, "objects.json has pending-owner cases");
        Expect.That(report.Passed == report.Total, "objects.json has cases that did not pass");
        using var file = VectorFile.Load(_run.Value.Spec, "objects.json");
        Expect.That(
            file.Cases.All(c => c.Status != "pending-owner"),
            "a case of objects.json is marked pending-owner"
        );
    }

    /// <summary>The scalar slots of objects.json (enums, flags, nullables of them) run on both wires.</summary>
    [Test]
    public void ObjectsJsonRunsTheScalarSlotsOnBothWires()
    {
        var report = _run.Value.Files["objects.json"];
        // Spec 5d4fdcb: the flags cases are 20 golden, 84 refuse and 5 write refusals.
        Expect.That(
            report.ByKind["enum"].Passed == 7
                && report.ByKind["flags"].Passed == 109
                && report.ByKind["nullable"].Passed >= 6,
            "the enum, flags and nullable cases of objects.json did not all pass"
        );
    }

    /// <summary>The refusals of the object and union JSON readers all run (OT-WIRE-023, 526, 531, 600).</summary>
    [Test]
    public void TheObjectAndUnionJsonRefusalsRun()
    {
        var report = _run.Value.Files["objects.json"];
        foreach (
            var id in new[]
            {
                "ref.refuse.json-array-of-values",
                "ref.refuse.json-keys-in-declaration-order",
                "ref.refuse.json-base-keys-last",
                "ref.refuse.json-unknown-member",
                "ref.refuse.json-case-variant-name",
                "ref.refuse.json-missing-last-member",
                "ref.refuse.json-duplicate-member",
                "ref.refuse.json-escaped-member-name",
                "ref.refuse.json-null-at-non-nullable",
                "ref.refuse.text-order-wrong-type-before-cut-json",
                "ref.refuse.text-order-syntax-before-wrong-type-json",
                "ref.refuse.depth-65-object-in-64-lists-json",
                "generic.refuse.json-keys-in-declaration-order",
                "union.refuse.json-type-not-first",
                "union.refuse.json-type-absent",
                "union.refuse.json-undeclared-case",
                "nullable.refuse.absent-nullable-member",
                "json.refuse.unsorted-key-json",
                "json.refuse.duplicate-key-json",
                "json.refuse.non-canonical-float-text",
                "json.refuse.repeated-key-not-adjacent-json",
            }
        )
        {
            Expect.That(report.PassedIds.Contains(id), $"{id} did not pass");
        }
    }

    /// <summary>The refusals of the MessagePack readers of objects, unions and json trees all run (OT-WIRE-007, 512, 521, 531, 541, 600).</summary>
    [Test]
    public void TheObjectAndUnionMessagePackRefusalsRun()
    {
        var report = _run.Value.Files["objects.json"];
        foreach (
            var id in new[]
            {
                "ref.refuse.map-form-with-names",
                "ref.refuse.array-short-by-one",
                "ref.refuse.empty-array",
                "ref.refuse.array-long-by-one",
                "ref.refuse.array16-header-for-five",
                "ref.refuse.nil-at-non-nullable",
                "ref.refuse.nested-object-short",
                "ref.refuse.header-counts-more-than-remain",
                "ref.refuse.array32-header-exceeds-body",
                "ref.refuse.leaf-blocks-swapped",
                "ref.refuse.text-order-wrong-type-before-syntax-msgpack",
                "ref.refuse.text-order-syntax-before-wrong-type-msgpack",
                "ref.refuse.depth-65-object-in-64-lists-msgpack",
                "generic.refuse.short-array",
                "union.refuse.empty-array",
                "union.refuse.string-tag",
                "union.refuse.undeclared-tag",
                "union.refuse.case-array-short",
                "union.refuse.case-array-long",
                "union.refuse.type-tag-map-form",
                "json.refuse.integral-double",
                "json.refuse.integer-above-int64",
                "json.refuse.nan",
                "json.refuse.bin",
                "json.refuse.duplicate-key-msgpack",
                "json.refuse.unsorted-key-msgpack",
                "json.refuse.repeated-key-not-adjacent-msgpack",
                "json.refuse.depth-65",
                "json.refuse.whole-1e21-json",
                "json.refuse.whole-minus-1e21-json",
                "json.refuse.whole-largest-finite-json",
                "json.refuse.whole-2-pow-63-msgpack",
                "json.refuse.whole-minus-2-pow-63-msgpack",
                "json.refuse.whole-below-minus-2-pow-63-msgpack",
                "json.refuse.whole-1e20-msgpack",
                "json.refuse.whole-1e21-msgpack",
                "json.refuse.whole-largest-finite-msgpack",
            }
        )
        {
            Expect.That(report.PassedIds.Contains(id), $"{id} did not pass");
        }
    }

    /// <summary>
    /// The writes of objects, unions and json trees that must be refused run on both writers, depth 65 under
    /// 64 lists included (OT-WIRE-604).
    /// </summary>
    [Test]
    public void TheObjectAndJsonTreeWriteRefusalsRun()
    {
        var report = _run.Value.Files["objects.json"];
        foreach (
            var id in new[]
            {
                "ref.write-refuse.null-in-non-nullable",
                "ref.write-refuse.depth-65-object-in-64-lists",
                "union.write-refuse.depth-65-in-64-lists",
                "json.write-refuse.integral-double",
                "json.write-refuse.nan",
                "json.write-refuse.depth-65-arrays-empty-innermost",
                "json.write-refuse.depth-65-objects-first-mixed-holding-a-value",
            }
        )
        {
            Expect.That(report.PassedIds.Contains(id), $"{id} did not pass");
        }
    }

    /// <summary>
    /// The runner computes the rank of every member of the fixture from level, order and name (OT-WIRE-523) and
    /// compares it with the stated position (OT-WIRE-524): a disagreement fails here and in every case on the type.
    /// </summary>
    [Test]
    public void TheFixturePositionsAreTheRanks()
    {
        var catalog = FixtureCatalog.Fixture;
        var objects = catalog.Types.Where(t => t.Entry == "object").ToList();
        Expect.That(objects.Count > 10, "the fixture has too few object types");
        foreach (var type in objects)
        {
            var arguments = type.Parameters.Select(_ => new TypeExpr("int32", [])).ToList();
            var layout = catalog.Layout(new TypeExpr(type.Name, arguments));
            var stated = catalog.Chain(type.Name).SelectMany(t => t.Members).Count();
            Expect.That(
                layout.Count == stated,
                $"{type.Name} has {layout.Count} ranked members, {stated} declared"
            );
            Expect.That(
                layout.Select((m, i) => m.Position == i).All(ok => ok),
                $"{type.Name} lists positions that are not 0 to N - 1 in rank order"
            );
        }
    }

    /// <summary>generator-diagnostics.json: the 30 cases of what a generator refuses and accepts (OT-WIRE-523, 524, 527, 514, a union case id included).</summary>
    [Test]
    public void GeneratorDiagnosticsPass()
    {
        var (total, failures) = DiagnosticsRunner.Run(_run.Value.Spec);
        Console.WriteLine($"generator-diagnostics.json total {total} failed {failures.Count}");
        Expect.That(total == 34, $"generator-diagnostics.json holds {total} cases, expected 34");
        Expect.That(failures.Count == 0, Describe(failures));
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
