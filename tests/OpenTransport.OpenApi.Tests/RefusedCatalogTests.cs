// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// The emitter is handed a catalog a caller did not check (#89): it either writes a document or refuses with an
/// <see cref="OpenApiException"/>, and it does not run for ever or overrun the stack. Every catalog of the spec's
/// <c>refusals.json</c> goes through it (none throws another exception); a build must not be able to hang on a generic that expands
/// without end.
/// </summary>
internal sealed class RefusedCatalogTests
{
    // The bound ends a call that would never return. A case takes milliseconds alone, but this assembly runs its tests in
    // parallel on a busy machine, so the bound is far above what a case needs.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// An entry of a list that is no object (a service, a hub, an operation, a type, a member, an enum member, a union
    /// case, a parameter) or a closed use that is no string is refused, not skipped: the reader accepts one form only
    /// (#58).
    /// </summary>
    [Test]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "closedUses": [{}] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s", "hubs": [7], "operations": [] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s", "hubs": [], "operations": ["x"] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "U", "entry": "union", "cases": [3] }] }"""
    )]
    [Arguments("""{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [1] }""")]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "A", "entry": "object", "members": ["x"] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "E", "entry": "enum", "underlying": "int32", "members": [5] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "E", "entry": "enum", "underlying": "int32", "members": [{ "name": "a" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "closedUses": [7] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": ["s"] }"""
    )]
    public void AnEntryThatIsNoObjectIsRefusedNotSkipped(string catalog)
    {
        try
        {
            _ = OpenApiEmitter.Emit(catalog);
        }
        catch (OpenApiException e)
        {
            Expect.That(e.Code == "invalid-catalog", e.Code);
            return;
        }

        throw new InvalidOperationException("the catalog was emitted");
    }

    /// <summary>
    /// A required key that a catalog does not have (or holds as <c>null</c>) is a refused catalog with an
    /// <see cref="OpenApiException"/>, not a <see cref="NullReferenceException"/>: <c>OpenApiEmitter.Emit</c> called
    /// directly has not been through the check that <c>emit-openapi</c> runs first (#157).
    /// </summary>
    [Test]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "T" }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "T", "entry": null }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "entry": "object", "members": [] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": null, "entry": "object", "members": [] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "T", "entry": "object", "members": [{ "type": "string" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "T", "entry": "object", "members": [{ "name": "a" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "E", "entry": "enum", "underlying": "int32", "members": [{ "value": 1 }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "E", "entry": "enum", "underlying": "int32", "members": [{ "name": "A" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "E", "entry": "enum", "underlying": "int32", "members": [{ "name": "A", "value": null }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "U", "entry": "union", "cases": [{ "type": "string" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [{ "name": "U", "entry": "union", "cases": [{ "id": "a" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": null }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "hubs": [{ "pattern": "p" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "hubs": [{ "id": "h" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "shape": "unary", "method": "GET", "response": "string" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "name": "o", "method": "GET", "response": "string" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "name": "o", "shape": "unary", "transports": ["rest"], "response": "string" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "name": "o", "shape": "unary", "method": "GET" }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "name": "o", "shape": "unary", "method": "GET", "response": "string", "parameters": [{ "type": "string" }] }] }] }"""
    )]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [], "services": [{ "id": "s", "operations": [{ "name": "o", "shape": "unary", "method": "GET", "response": "string", "parameters": [{ "name": "p" }] }] }] }"""
    )]
    public void ARequiredKeyThatIsMissingIsRefusedWithAnOpenApiException(string catalog)
    {
        try
        {
            _ = OpenApiEmitter.Emit(catalog);
        }
        catch (OpenApiException e)
        {
            Expect.That(e.Code == "invalid-catalog", e.Code);
            return;
        }

        throw new InvalidOperationException("the catalog was emitted");
    }

    [Test]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asks what else the emitter throws: any exception that is not an OpenApiException is a failure it reports by name."
    )]
    public void EveryRefusedCatalogIsEmittedOrRefusedWithAnOpenApiExceptionAndNeverHangs()
    {
        var path = Path.Combine(SpecLocator.Find(), "conformance", "catalog", "refusals.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var failures = new List<string>();
        var count = 0;
        foreach (var item in document.RootElement.GetProperty("cases"u8).EnumerateArray())
        {
            count++;
            var id = item.GetProperty("id"u8).GetString()!;
            var text = item.TryGetProperty("catalogText"u8, out var raw)
                ? raw.GetString()!
                : item.GetProperty("catalog"u8).GetRawText();
            var answer = Answer(() =>
            {
                try
                {
                    _ = OpenApiEmitter.Emit(text);
                    return null;
                }
                catch (OpenApiException)
                {
                    return null;
                }
                catch (Exception e)
                {
                    return e.GetType().Name + ": " + e.Message + " at " + FirstFrames(e);
                }
            });
            if (answer.Done is false)
            {
                failures.Add(id + ": no answer in " + Bound.TotalSeconds + " s");
            }
            else if (answer.Value is not null)
            {
                failures.Add(id + ": " + answer.Value);
            }
        }

        Expect.That(
            failures.Count == 0,
            failures.Count + " cases:\n" + string.Join("\n", failures)
        );
        Expect.That(count == 572, "refusals.json holds " + count + " cases");
    }

    private static string FirstFrames(Exception e) =>
        string.Join(" <- ", (e.StackTrace ?? "").Split('\n').Take(4).Select(l => l.Trim()));

    // A thread of its own, not the thread pool: a pool that other tests keep busy would delay the start and look like a hang.
    private static (bool Done, string? Value) Answer(Func<string?> work)
    {
        string? value = null;
        var thread = new Thread(() => value = work()) { IsBackground = true };
        thread.Start();
        return thread.Join(Bound) ? (true, value) : (false, null);
    }

    private static string Outcome(string catalog)
    {
        var answer = Answer(() =>
        {
            try
            {
                _ = OpenApiEmitter.Emit(catalog);
                return "emitted";
            }
            catch (OpenApiException e)
            {
                return "refused: " + e.Message;
            }
        });
        return answer.Done ? answer.Value! : "no answer in " + Bound.TotalSeconds + " s";
    }

    private static string One(string types, string closedUses = "") =>
        $$"""{"format":"1.0","info":{"title":"t","version":"1"},"types":[{{types}}]{{closedUses}}}""";

    private const string BOX =
        """{"name":"Box","entry":"object","parameters":["T"],"members":[{"name":"v","type":"T","position":0}]}""";

    private const string PAIR =
        """{"name":"Pair","entry":"object","parameters":["A","B"],"members":[{"name":"a","type":"A","position":0},{"name":"b","type":"B","position":1}]}""";

    /// <summary>
    /// What would never end is refused, and why is named: a template whose member closes it again with a larger argument
    /// (nesting, OT-CAT-053), one whose argument is used twice at every closing (the text doubles, 1,024 parts,
    /// OT-CAT-022), and a type expression nested without end (no type expression). None fills the memory or overruns the
    /// stack. The breadth of one use site (512 closed types) is the check's: `emit-openapi` runs it first.
    /// </summary>
    [Test]
    public void ACatalogThatExpandsWithoutEndOrNestsWithoutEndIsRefusedAndSaysWhy()
    {
        var deeper = One(
            BOX
                + ""","""
                + """{"name":"Node","entry":"object","parameters":["T"],"members":[{"name":"next","type":"Node<Box<T>>","position":0}]}""",
            ""","closedUses":["Node<int32>"]"""
        );
        var doubling = One(
            PAIR
                + ""","""
                + """{"name":"Dup","entry":"object","parameters":["T"],"members":[{"name":"next","type":"Dup<Pair<T,T>>","position":0}]}""",
            ""","closedUses":["Dup<int32>"]"""
        );
        var nested = One(
            $$"""{"name":"A","entry":"object","members":[{"name":"m","type":"{{string.Concat(Enumerable.Repeat("list<", 100_000))}}int32{{new string('>', 100_000)}}","position":0}]}"""
        );
        (string Name, string Catalog, string Reason)[] cases =
        [
            ("deeper", deeper, "type-nesting-too-deep"),
            ("doubling", doubling, "generic-instantiation-limit"),
            ("nested", nested, "type-nesting-too-deep"),
        ];
        foreach (var (name, catalog, reason) in cases)
        {
            var outcome = Outcome(catalog);
            Expect.That(
                outcome.StartsWith("refused: ", StringComparison.Ordinal)
                    && outcome.Contains(reason, StringComparison.Ordinal),
                name + ": " + outcome
            );
        }
    }

    private static string Members(string type) =>
        One(
            $$"""{"name":"A","entry":"object","members":[{"name":"m","type":"{{type}}","position":0}]}"""
        );

    /// <summary>
    /// The guard of OT-CAT-022 is 130 syntactic levels, the most a valid expression has (64 lists, 65 nullables and the kind): the
    /// expression of 130 is emitted, the one of 131 is refused <c>type-nesting-too-deep</c> before it is built.
    /// </summary>
    [Test]
    public void TheParseGuardIs130SyntacticLevels()
    {
        // 64 x (nullable<list<) + nullable<int32 : 64 + 64 + 1 nullables and lists, and the kind
        var atTheLimit =
            string.Concat(Enumerable.Repeat("nullable<list<", 64))
            + "nullable<int32"
            + new string('>', 64 * 2 + 1);
        Expect.That(Outcome(Members(atTheLimit)) == "emitted", Outcome(Members(atTheLimit)));
        var over = "nullable<" + atTheLimit + ">";
        var outcome = Outcome(Members(over));
        Expect.That(
            outcome.StartsWith("refused: ", StringComparison.Ordinal)
                && outcome.Contains("type-nesting-too-deep", StringComparison.Ordinal),
            outcome
        );
    }

    /// <summary>
    /// The limits that stop the emitter do not refuse what the spec accepts (OT-CAT-053, OT-CAT-022): a list of 64 levels,
    /// <c>nullable</c> between levels (it adds none), a closed generic of exactly 64 levels, and a chain of 70 templates
    /// that each close the next once.
    /// </summary>
    [Test]
    public void ACatalogThatStaysWithinTheLimitsOfTheSpecIsEmitted()
    {
        var deep = string.Concat(Enumerable.Repeat("list<", 64)) + "int32" + new string('>', 64);
        var interleaved =
            string.Concat(Enumerable.Repeat("list<nullable<", 40))
            + "int32"
            + string.Concat(Enumerable.Repeat(">>", 40));
        var boxes = string.Concat(Enumerable.Repeat("Box<", 64)) + "int32" + new string('>', 64);
        var chain = new System.Text.StringBuilder();
        for (var i = 1; i <= 70; i++)
        {
            var next = i < 70 ? "T" + (i + 1) + "<X>" : "X";
            chain.Append(
                CultureInfo.InvariantCulture,
                $$"""{"name":"T{{i}}","entry":"object","parameters":["X"],"members":[{"name":"m","type":"{{next}}","position":0}]},"""
            );
        }

        var member = (string type) =>
            $$"""{"name":"A","entry":"object","members":[{"name":"m","type":"{{type}}","position":0}]}""";
        (string Name, string Catalog)[] cases =
        [
            ("64 lists", One(member(deep))),
            ("nullable between", One(member(interleaved))),
            ("64 boxes", One(BOX + "," + member("int32"), $$""","closedUses":["{{boxes}}"]""")),
            ("chain of 70", One(chain + member("T1<int32>"))),
        ];
        foreach (var (name, catalog) in cases)
        {
            var outcome = Outcome(catalog);
            Expect.That(outcome == "emitted", name + ": " + outcome);
        }
    }

    /// <summary>A closed generic of 65 levels is refused as the spec refuses it (OT-CAT-053), 64 is the edge.</summary>
    [Test]
    public void AClosedGenericOfSixtyFiveLevelsIsRefused()
    {
        var boxes = string.Concat(Enumerable.Repeat("Box<", 65)) + "int32" + new string('>', 65);
        var outcome = Outcome(One(BOX, $$""","closedUses":["{{boxes}}"]"""));
        Expect.That(
            outcome.StartsWith("refused: ", StringComparison.Ordinal)
                && outcome.Contains("type-nesting-too-deep", StringComparison.Ordinal),
            outcome
        );
    }
}
