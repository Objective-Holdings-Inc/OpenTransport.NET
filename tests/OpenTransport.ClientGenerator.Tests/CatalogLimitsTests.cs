using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The work a catalog can ask of the reader is bounded (OT-CAT-021, 022, 053): a type expression is refused before it is
/// built, a closed use counts once for the catalog in every services mode, and the parent chains of a catalog are judged once.
/// </summary>
internal sealed class CatalogLimitsTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static string Describe(IEnumerable<Finding> findings) =>
        string.Join("; ", findings.Take(20).Select(f => f.Code + " " + f.Path));

    [Test]
    public void ATypeExpressionOfMoreThan130SyntacticLevelsIsRefusedBeforeItIsBuilt()
    {
        var nested =
            string.Concat(Enumerable.Repeat("list<", 600)) + "int32" + new string('>', 600);
        var catalog = Utf8(
            $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [ { "name": "Deep", "entry": "object", "members": [ { "name": "x", "type": "{{nested}}", "position": 0 } ] } ],
              "services": [] }
            """
        );
        foreach (var mode in new[] { ServicesMode.Generate, ServicesMode.Ignored })
        {
            var read = CatalogReader.Read(catalog, mode);
            var finding = read.Findings.SingleOrDefault();
            Expect.That(
                read.Model is null
                    && finding is { Code: "type-nesting-too-deep", Path: "/types/0/members/0/type" }
                    && finding.Message.Contains(
                        "more than 130 syntactic levels",
                        StringComparison.Ordinal
                    ),
                Describe(read.Findings)
            );
        }
    }

    /// <summary>A catalog whose template <c>F1</c> closes to a member of twice the parts at each level of 40.</summary>
    private static byte[] Doubling()
    {
        var text = new StringBuilder(
            """
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Pair", "entry": "object", "parameters": ["A", "B"], "members": [ { "name": "first", "type": "A", "position": 0 }, { "name": "second", "type": "B", "position": 1 } ] },
                { "name": "Req", "entry": "object", "members": [ { "name": "flag", "type": "boolean", "clientDefault": false, "position": 0 } ] },
                { "name": "Empty", "entry": "object", "members": [] },
            """
        );
        for (var level = 1; level <= 40; level++)
        {
            text.Append(
                level < 40
                    ? $$"""{ "name": "F{{level}}", "entry": "object", "parameters": ["X"], "members": [ { "name": "next", "type": "F{{level + 1}}<Pair<X,X>>", "position": 0 } ] },"""
                    : """{ "name": "F40", "entry": "object", "parameters": ["X"], "members": [ { "name": "value", "type": "X", "position": 0 } ] }"""
            );
        }

        text.Append(
            """
              ],
              "services": [ { "id": "main", "pattern": "api", "mount": "main/session", "operations": [
                { "name": "Put", "pattern": "put", "shape": "unary", "method": "POST", "transports": ["rest", "websocket", "webtransport"], "parameters": [], "request": "Req", "response": "F1<int32>", "problems": [] }
              ], "hubs": [] } ] }
            """
        );
        return Utf8(text.ToString());
    }

    [Test]
    public void TheClosedUsesOfTheServicesCountInEveryServicesModeAndTheClientDefaultWalkStopsAtTheLimit()
    {
        var catalog = Doubling();
        var byDefault = CatalogReader.Read(catalog);
        var ignored = CatalogReader.Read(catalog, ServicesMode.Ignored);
        var limit = byDefault.Findings.Where(f => f.Code == "generic-instantiation-limit").ToList();
        Expect.That(
            limit.Count == 1 && limit[0].Path.StartsWith("/services/0/", StringComparison.Ordinal),
            Describe(byDefault.Findings)
        );
        // The walk meets a use the limit refused, so every clientDefault counts as reachable from a read (OT-CAT-111).
        foreach (var read in new[] { byDefault, ignored })
        {
            Expect.That(
                read.Findings.Any(f =>
                    f.Code == "client-default-on-read"
                    && f.Path == "/types/1/members/0/clientDefault"
                ),
                Describe(read.Findings)
            );
        }

        var expected = byDefault.Findings.Select(f => (f.Code, f.Path)).ToList();
        Expect.That(
            ignored.Findings.Any(f =>
                f.Code == "generic-instantiation-limit" && f.Path == limit[0].Path
            )
                && ignored.Findings.All(f => expected.Contains((f.Code, f.Path)))
                && ignored.Findings.All(f =>
                    f.Code == "generic-instantiation-limit"
                    || !f.Path.StartsWith("/services/", StringComparison.Ordinal)
                ),
            "ignoring the services keeps the limit, which the walk meets as it does by default: "
                + Describe(ignored.Findings)
        );
    }

    [Test]
    public void AParentThatParentCycleRefusesIsNotFollowedByTheFiniteValueCheck()
    {
        var read = CatalogReader.Read(
            Utf8(
                """
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [
                    { "name": "Left", "entry": "object", "abstract": true, "parent": "Right", "members": [] },
                    { "name": "Right", "entry": "object", "abstract": true, "parent": "Left", "members": [] },
                    { "name": "Leaf", "entry": "object", "parent": "Left", "members": [] },
                    { "name": "Holder", "entry": "object", "members": [ { "name": "leaf", "type": "Leaf", "position": 0 } ] } ],
                  "services": [] }
                """
            )
        );
        Expect.That(
            read.Findings.Any(f => f.Code == "parent-cycle")
                && read.Findings.All(f => f.Code != "uninhabitable-type"),
            Describe(read.Findings)
        );
    }

    [Test]
    public void ATypeThatRepeatsTheNameOfItsOwnParentIsAParentCycle()
    {
        var read = CatalogReader.Read(
            Utf8(
                """
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [
                    { "name": "X", "entry": "object", "abstract": true, "members": [] },
                    { "name": "X", "entry": "object", "parent": "X", "members": [] } ],
                  "services": [] }
                """
            )
        );
        Expect.That(
            read.Findings.Any(f => f.Code == "parent-cycle" && f.Path == "/types/1/parent"),
            Describe(read.Findings)
        );
    }

    private static string CatalogText(Action<StringBuilder> types, string services = "[]")
    {
        var text = new StringBuilder(
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1.0\" }, \"types\": ["
        );
        types(text);
        return text.Append("], \"services\": ").Append(services).Append(" }").ToString();
    }

    [Test]
    [Timeout(120_000)]
    public void ManyLeavesUnderOneRootWithManyMembersAreJudgedByTheirOwnMembers(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 10,000 members at the root and 20,000 leaves: each leaf's position is the members above it, never a sort of them.
        var read = CatalogReader.Read(
            Utf8(
                CatalogText(text =>
                {
                    text.Append(
                        "{ \"name\": \"Root\", \"entry\": \"object\", \"abstract\": true, \"members\": ["
                    );
                    for (var i = 0; i < 10_000; i++)
                    {
                        text.Append(i > 0 ? "," : string.Empty)
                            .Append(
                                CultureInfo.InvariantCulture,
                                $"{{ \"name\": \"m{i:D5}\", \"type\": \"string\", \"position\": {i} }}"
                            );
                    }

                    text.Append("] }");
                    for (var i = 0; i < 20_000; i++)
                    {
                        text.Append(
                            CultureInfo.InvariantCulture,
                            $", {{ \"name\": \"Leaf{i}\", \"entry\": \"object\", \"parent\": \"Root\", \"members\": [ {{ \"name\": \"x\", \"type\": \"string\", \"position\": 10000 }} ] }}"
                        );
                    }
                })
            )
        );
        Expect.That(read.Model is not null, Describe(read.Findings));
    }

    [Test]
    [Timeout(120_000)]
    public void AUnionOf20000CasesIsJudgedOnce(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = CatalogReader.Read(
            Utf8(
                CatalogText(text =>
                {
                    text.Append(
                        "{ \"name\": \"U\", \"entry\": \"union\", \"members\": [], \"cases\": ["
                    );
                    for (var i = 0; i < 20_000; i++)
                    {
                        text.Append(i > 0 ? "," : string.Empty)
                            .Append(
                                CultureInfo.InvariantCulture,
                                $"{{ \"id\": \"c{i:D5}\", \"type\": \"C{i:D5}\", \"tag\": {i} }}"
                            );
                    }

                    text.Append("] }");
                    for (var i = 0; i < 20_000; i++)
                    {
                        text.Append(
                            CultureInfo.InvariantCulture,
                            $", {{ \"name\": \"C{i:D5}\", \"entry\": \"object\", \"parent\": \"U\", \"members\": [] }}"
                        );
                    }
                })
            )
        );
        Expect.That(read.Model is not null, Describe(read.Findings));
    }

    [Test]
    [Timeout(120_000)]
    public void AChainOf20000TemplatesThatNameEachOtherIsJudgedOnce(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = CatalogReader.Read(
            Utf8(
                CatalogText(text =>
                {
                    for (var i = 0; i < 20_000; i++)
                    {
                        var member = i < 19_999 ? $"\"type\": \"T{i + 1}<X>\"" : "\"type\": \"X\"";
                        text.Append(i > 0 ? "," : string.Empty)
                            .Append(
                                CultureInfo.InvariantCulture,
                                $"{{ \"name\": \"T{i}\", \"entry\": \"object\", \"parameters\": [\"X\"], \"members\": [ {{ \"name\": \"v\", {member}, \"position\": 0 }} ] }}"
                            );
                    }
                })
            )
        );
        Expect.That(read.Model is not null, Describe(read.Findings));
    }

    private static string Services(IEnumerable<string> mounts) =>
        "["
        + string.Join(
            ",",
            mounts.Select(
                (mount, i) =>
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{{ \"id\": \"s{i:D4}\", \"pattern\": \"api{i:D4}\", \"mount\": \"{mount}\", \"operations\": [], \"hubs\": [] }}"
                    )
            )
        )
        + "]";

    [Test]
    [Timeout(120_000)]
    public void ThousandsOfServicesWithTheirOwnMountsAreComparedOnceAndTwoThatDifferInCaseAreOneFault(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mounts = Enumerable
            .Range(0, 4_000)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"mount{i:D4}/session"))
            .Append("MOUNT0007/session")
            .ToList();
        var read = CatalogReader.Read(Utf8(CatalogText(_ => { }, Services(mounts))));
        var collisions = read.Findings.Where(f => f.Code == "duplicate-mount").ToList();
        Expect.That(
            collisions.Count == 1 && collisions[0].Path == "/services/4000/mount",
            Describe(read.Findings)
        );
    }

    [Test]
    public void AClosedUseThatAnotherEntryHoldsInItsArgumentsIsRedundantEvenWhenItsTemplateIgnoresThem()
    {
        var read = CatalogReader.Read(
            Utf8(
                """
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [
                    { "name": "Box", "entry": "object", "parameters": ["T"], "members": [ { "name": "v", "type": "T", "position": 0 } ] },
                    { "name": "Tag", "entry": "object", "parameters": ["T"], "members": [ { "name": "n", "type": "string", "position": 0 } ] } ],
                  "services": [],
                  "closedUses": [ "Box<int32>", "Tag<Box<int32>>" ] }
                """
            )
        );
        Expect.That(
            read.Findings.Any(f => f.Code == "redundant-closed-use" && f.Path == "/closedUses/0"),
            Describe(read.Findings)
        );
    }

    [Test]
    public void TwoTemplatesOfOneNameAreAFindingAndNotACrash()
    {
        var read = CatalogReader.Read(
            Utf8(
                """
                { "format": "1.0", "info": { "title": "t", "version": "1.0" },
                  "types": [
                    { "name": "Box", "entry": "object", "parameters": ["T"], "members": [ { "name": "v", "type": "T", "position": 0 } ] },
                    { "name": "Box", "entry": "object", "parameters": ["T"], "members": [ { "name": "v", "type": "T", "position": 0 } ] } ],
                  "services": [] }
                """
            )
        );
        Expect.That(
            read.Findings.Any(f => f.Code == "duplicate-type-name" && f.Path == "/types/1/name"),
            Describe(read.Findings)
        );
    }

    [Test]
    public void AChainOfNullablesIsOneFaultReportedAtTheOutermostLevel()
    {
        var read = CatalogReader.Read(
            Utf8(
                CatalogText(text =>
                    text.Append(
                        """{ "name": "A", "entry": "object", "members": [ { "name": "x", "type": "nullable<nullable<nullable<int32>>>", "position": 0 } ] }"""
                    )
                )
            )
        );
        var nested = read.Findings.Where(f => f.Code == "nested-nullable").ToList();
        Expect.That(
            nested.Count == 1 && nested[0].Path == "/types/0/members/0/type",
            Describe(read.Findings)
        );
    }

    private static string Chained(int count, bool ring)
    {
        var text = new StringBuilder(
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1.0\" }, \"types\": ["
        );
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            var parent =
                i > 0 ? $", \"parent\": \"T{i - 1}\""
                : ring ? $", \"parent\": \"T{count - 1}\""
                : string.Empty;
            var abstractType = i < count - 1 || ring ? ", \"abstract\": true" : string.Empty;
            var declaration =
                $"{{ \"name\": \"T{i}\", \"entry\": \"object\"{abstractType}{parent}, \"members\": [] }}";
            text.Append(declaration);
        }

        return text.Append("], \"services\": [] }").ToString();
    }

    [Test]
    [Timeout(120_000)]
    public void AChainOf30000TypesIsJudgedOnceAndTheTooDeepTypeIsReportedOnce(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = CatalogReader.Read(Utf8(Chained(30_000, ring: false)));
        var deep = read.Findings.Where(f => f.Code == "parent-chain-too-deep").ToList();
        Expect.That(
            deep.Count == 1
                && deep[0].Path == "/types/65/parent"
                && read.Findings.All(f => f.Code != "parent-cycle"),
            Describe(read.Findings)
        );
    }

    [Test]
    [Timeout(120_000)]
    public void ARingOf2000ParentsIsACycleForEachOfItsTypes(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = CatalogReader.Read(Utf8(Chained(2_000, ring: true)));
        Expect.That(
            read.Findings.Count(f => f.Code == "parent-cycle") == 2_000
                && read.Findings.All(f => f.Code != "parent-chain-too-deep"),
            Describe(read.Findings)
        );
    }
}
