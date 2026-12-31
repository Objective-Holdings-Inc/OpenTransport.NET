// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// Total per-emit bounds on the size of one OpenAPI document (#173), and structural invariants of emitted Golden
/// documents (#58 item 4: unique operationIds and resolved <c>$ref</c> targets).
/// </summary>
internal sealed class EmitBoundsAndLeftoversTests
{
    /// <summary>
    /// Thirty-three independent use sites each closing 500 distinct types stay under the per-use-site bound (512)
    /// but exceed the total emit bound (16,384 closed schemas, OT-CAT-022): refused with
    /// <c>generic-instantiation-limit</c> (#173).
    /// </summary>
    [Test]
    public void TotalClosedSchemasAcrossUseSitesAreBounded()
    {
        const int Chains = 33;
        const int PerChain = 500;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        for (var c = 0; c < Chains; c++)
        {
            for (var i = 1; i < PerChain; i++)
            {
                catalog.Append(
                    CultureInfo.InvariantCulture,
                    $$"""{ "name": "C{{c}}T{{i}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "next", "type": "C{{c}}T{{i + 1}}<T>" }] },"""
                );
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "C{{c}}T{{PerChain}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T" }] },"""
            );
        }

        // Remove trailing comma after last type.
        catalog.Length--;
        catalog.Append(""" ], "closedUses": [ """);
        for (var c = 0; c < Chains; c++)
        {
            if (c > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(CultureInfo.InvariantCulture, $$""" "C{{c}}T1<int32>" """);
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog.ToString());
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// Declared subtypes copying a large ancestor chain cannot emit an unbounded number of properties in one
    /// document (#173): refused with <c>document-size-limit</c> at the property total of 1,048,576. A property is a leaf of
    /// about 155 bytes of compact JSON, so 64 MiB would refuse it first: the emit runs with a 256 MiB budget
    /// (<c>EmitWithBudget</c>), and the production budget is unchanged. The closed-use bound of OT-CAT-022 does not count
    /// them, so the refusal does not name it.
    /// </summary>
    [Test]
    public void TotalEmittedPropertiesAcrossDeclaredTypesAreBounded()
    {
        const int BaseMembers = 1000;
        const int Subtypes = 1050;
        const long PropertyTestBudget = 256L * 1024 * 1024;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        catalog.Append("""{ "name": "Base", "entry": "object", "abstract": true, "members": [ """);
        for (var m = 0; m < BaseMembers; m++)
        {
            if (m > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "m{{m}}", "type": "int32", "position": {{m}} }"""
            );
        }

        catalog.Append(" ] }");
        for (var s = 0; s < Subtypes; s++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "Sub{{s}}", "entry": "object", "parent": "Base", "members": [] }"""
            );
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.EmitWithBudget(catalog.ToString(), PropertyTestBudget);
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains(
                    "document-size-limit: the emitted document has more than 1048576 properties",
                    StringComparison.Ordinal
                ),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// Subtypes that copy a base with long descriptions stay under the property total but exceed the document's byte
    /// budget (#173): 2,000 inherited members of 4,096 characters each, copied by 20 subtypes, is about 160 MB of text.
    /// Refused with <c>document-size-limit</c> while the properties are built, not after the document is written.
    /// </summary>
    [Test]
    public void LongDescriptionsAcrossSubtypesAreBoundedByDocumentBytes()
    {
        const int BaseMembers = 2000;
        const int Subtypes = 20;
        var description = new string('d', 4096);
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        catalog.Append("""{ "name": "Base", "entry": "object", "abstract": true, "members": [ """);
        for (var m = 0; m < BaseMembers; m++)
        {
            if (m > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "m{{m}}", "type": "int32", "position": {{m}}, "description": "{{description}}" }"""
            );
        }

        catalog.Append(" ] }");
        for (var s = 0; s < Subtypes; s++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "Sub{{s}}", "entry": "object", "parent": "Base", "members": [] }"""
            );
        }

        catalog.Append(" ] }");

        OpenApiException? caught = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog.ToString());
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Code == "invalid-catalog"
                && caught.Message.Contains("document-size-limit", StringComparison.Ordinal),
            caught is null ? "the emitter wrote a document" : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// The writer counts the bytes it writes, so a tree of more than the document budget is refused whatever the
    /// emitter counted before it (#173).
    /// </summary>
    [Test]
    public void WriterRefusesOutputLargerThanTheDocumentBudget()
    {
        // 65 blocks of 1 MiB of text: 65 MiB, one block more than the 64 MiB budget.
        const int Blocks = 65;
        var text = new string('x', 1024 * 1024);
        var array = new JsonArray();
        for (var i = 0; i < Blocks; i++)
        {
            array.Add(text);
        }

        OpenApiException? caught = null;
        try
        {
            _ = JsonUtf8.Write(array);
        }
        catch (OpenApiException e)
        {
            caught = e;
        }

        Expect.That(
            caught is not null
                && caught.Message.Contains("document-size-limit", StringComparison.Ordinal),
            caught is null
                ? "the writer wrote more than the budget"
                : $"{caught.Code}: {caught.Message}"
        );
    }

    /// <summary>
    /// Closings with no members (#173, security review): an abstract template of 1,000 parameters, and a template whose
    /// parent closes it with its own parameter at every place, closed once for each of 40 declared types of 4,000-character
    /// names. Each closing's id, its generic arguments and their references are charged to the document budget before they
    /// are built, so the emit refuses with <c>document-size-limit</c> after a few closings. The bytes it allocates stay
    /// far below what building all forty closings takes.
    /// </summary>
    [Test]
    public void ClosingsWithNoMembersAreRefusedBeforeTheirTextIsBuilt()
    {
        const int Parameters = 1000;
        const int Names = 40;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        var parameterList = string.Join(
            ",",
            Enumerable.Range(0, Parameters).Select(i => "\"P" + i + "\"")
        );
        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "Q", "entry": "object", "abstract": true, "parameters": [{{parameterList}}], "members": [] }, """
        );
        var arguments = string.Join(",", Enumerable.Repeat("T", Parameters));
        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "P", "entry": "object", "parameters": ["T"], "parent": "Q<{{arguments}}>", "members": [] }"""
        );
        for (var i = 0; i < Names; i++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "N{{i}}{{new string('x', 4000)}}", "entry": "object", "members": [] }"""
            );
        }

        catalog.Append(" ], \"closedUses\": [ ");
        for (var i = 0; i < Names; i++)
        {
            if (i > 0)
            {
                catalog.Append(',');
            }

            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""  "P<N{{i}}{{new string('x', 4000)}}>" """
            );
        }

        catalog.Append(" ] }");

        var (error, allocated) = EmitAndMeasure(catalog.ToString());

        Expect.That(
            error is not null
                && error.Message.Contains("document-size-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        Expect.That(
            allocated < 512L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    /// <summary>
    /// A service pattern of 256,000 characters and 2,000 operations, each composing its path from it (#173, security
    /// review). The composed path and the path with its slash are temporaries, checked against the budget before they are
    /// built; the document keeps each path once, so the 64 MiB budget refuses after about 256 operations with
    /// <c>document-size-limit</c>. Building all 2,000 paths would allocate about 2 GB of temporaries.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void ComposedPathsAndSessionKeysAreChargedBeforeTheyAreBuilt(bool rest)
    {
        const int Operations = 2000;
        var pattern = new string('p', 256_000);
        var transports = rest ? "\"rest\"" : "\"websocket\"";
        var method = rest ? ", \"method\": \"GET\"" : "";
        var operations = new StringBuilder();
        for (var i = 0; i < Operations; i++)
        {
            if (i > 0)
            {
                operations.Append(',');
            }

            operations.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "op{{i}}", "shape": "unary", "transports": [{{transports}}]{{method}}, "pattern": "o{{i}}", "response": "string" }"""
            );
        }

        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \""
            + pattern
            + "\", \"operations\": [ "
            + operations
            + " ] } ] }";

        var (error, allocated) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Message.Contains("document-size-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        Expect.That(
            allocated < 512L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    /// <summary>
    /// A template of 200 parameters closed with a closed use whose argument has 21 parts, so the template's member has
    /// 4,201 parts once substituted (#173, security review). The parts of the substituted member are checked before its text
    /// is built: the emit refuses with <c>generic-instantiation-limit</c> without building the 16 million characters of
    /// the member's text.
    /// </summary>
    [Test]
    public void ASubstitutedMemberIsCheckedForPartsBeforeItsTextIsBuilt()
    {
        const int Wide = 200;
        const int Names = 20;
        var name = new string('n', 4000);
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        var wideParameters = string.Join(
            ",",
            Enumerable.Range(0, Wide).Select(i => "\"W" + i + "\"")
        );
        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "Big", "entry": "object", "parameters": [{{wideParameters}}], "members": [] }, """
        );
        var pickParameters = string.Join(
            ",",
            Enumerable.Range(0, Names).Select(i => "\"K" + i + "\"")
        );
        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "Pick", "entry": "object", "parameters": [{{pickParameters}}], "members": [] }, """
        );
        var bigArguments = string.Join(",", Enumerable.Repeat("T", Wide));
        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "Foo", "entry": "object", "parameters": ["T"], "members": [{ "name": "big", "type": "Big<{{bigArguments}}>" }] }"""
        );
        for (var i = 0; i < Names; i++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$""", { "name": "D{{i}}{{name}}", "entry": "object", "members": [] }"""
            );
        }

        var picked = string.Join(",", Enumerable.Range(0, Names).Select(i => "D" + i + name));
        catalog.Append(" ], \"closedUses\": [ \"Foo<Pick<" + picked + ">>\" ] }");

        var (error, allocated) = EmitAndMeasure(catalog.ToString());

        Expect.That(
            error is not null
                && error.Code == "invalid-catalog"
                && error.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        Expect.That(
            allocated < 64L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    [Test]
    [Arguments("notes")]
    [Arguments("shapes")]
    public void GoldenDocumentsHaveUniqueOperationIdsAndResolvedRefs(string name)
    {
        var document = Workspace.Emit(Workspace.Golden(name)).AsObject();
        var schemas = document["components"]!["schemas"]!.AsObject();
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, pathItem) in document["paths"]!.AsObject())
        {
            foreach (var (key, value) in pathItem!.AsObject())
            {
                if (key is "parameters" or "x-opentransport")
                {
                    continue;
                }

                var operationId = value!["operationId"]!.GetValue<string>();
                Expect.That(
                    operationIds.Add(operationId),
                    $"duplicate operationId '{operationId}' in {name}"
                );
            }
        }

        const string SchemaPrefix = "#/components/schemas/";
        var refs = new List<string>();
        CollectRefs(document, refs);
        Expect.That(refs.Count > 0, $"expected at least one $ref in {name}");
        foreach (var reference in refs)
        {
            Expect.That(
                reference.StartsWith(SchemaPrefix, StringComparison.Ordinal)
                    && schemas.ContainsKey(reference[SchemaPrefix.Length..]),
                $"unresolved $ref '{reference}' in {name}"
            );
        }
    }

    /// <summary>
    /// A closed use whose one member closes a template with 1,000 arguments, each the name of 1,100,000 characters (review
    /// finding S1, #173). The id of the closing is 1.1 billion characters, and it is refused by its length before it is
    /// built: the emit refuses with <c>document-size-limit</c> and allocates little. Before the fix the id was built first.
    /// </summary>
    [Test]
    public void ALongNameClosedThousandTimesIsRefusedBeforeItsIdIsBuilt()
    {
        const int Wide = 1000;
        var longName = new string('L', 1_100_000);
        var parameters = string.Join(",", Enumerable.Range(0, Wide).Select(i => "\"T" + i + "\""));
        var arguments = string.Join(",", Enumerable.Repeat("T", Wide));
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [ "
            + "{ \"name\": \"Box\", \"entry\": \"object\", \"parameters\": ["
            + parameters
            + "], \"members\": [] }, "
            + "{ \"name\": \"Holder\", \"entry\": \"object\", \"parameters\": [\"T\"], \"members\": [{ \"name\": \"big\", \"type\": \"Box<"
            + arguments
            + ">\" }] }, "
            + "{ \"name\": \""
            + longName
            + "\", \"entry\": \"object\", \"members\": [] } ], "
            + "\"closedUses\": [ \"Holder<"
            + longName
            + ">\" ] }";

        var (error, allocated) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Code == "invalid-catalog"
                && error.Message.Contains("document-size-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        Expect.That(
            allocated < 256L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    /// <summary>
    /// A service whose 10,000 roles every operation inherits (review finding S2, #173). Each operation writes a copy of the
    /// roles, so 1,000 operations write 10 million role strings. The roles are charged before each is copied: the emit
    /// refuses with <c>document-size-limit</c> after the budget's worth of them, not after copying all of them.
    /// </summary>
    [Test]
    public void InheritedRolesAndOperationsAreChargedBeforeTheyAreCopied()
    {
        const int Roles = 10_000;
        const int Operations = 1000;
        var roles = string.Join(
            ",",
            Enumerable
                .Range(0, Roles)
                .Select(i =>
                    "\""
                    + "R"
                    + i.ToString("D5", CultureInfo.InvariantCulture)
                    + new string('r', 30)
                    + "\""
                )
        );
        var operations = string.Join(
            ",",
            Enumerable
                .Range(0, Operations)
                .Select(i =>
                    $"{{ \"name\": \"op{i}\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o{i}\", \"response\": \"string\" }}"
                )
        );
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"security\": { \"roles\": ["
            + roles
            + "] }, \"operations\": [ "
            + operations
            + " ] } ] }";

        var (error, allocated) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Message.Contains("document-size-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        Expect.That(
            allocated < 512L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    /// <summary>
    /// 1,000 operations, each declaring the same 2,000 problem statuses (the catalog accepts any integer). Each problem
    /// response is a status key, a description and two problem media types, and it is charged before it is built, so the
    /// 64 MiB text budget refuses the document with <c>document-size-limit</c> before all 2 million responses exist (review
    /// finding S2, #173).
    /// </summary>
    [Test]
    public void ProblemResponsesAreChargedBeforeTheyAreBuilt()
    {
        const int Operations = 1000;
        const int Statuses = 2000;
        var problems = string.Join(",", Enumerable.Range(1000, Statuses));
        var operations = string.Join(
            ",",
            Enumerable
                .Range(0, Operations)
                .Select(i =>
                    $"{{ \"name\": \"op{i}\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o{i}\", \"response\": \"string\", \"problems\": [{problems}] }}"
                )
        );
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + operations
            + " ] } ] }";

        var (error, allocated) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Message.Contains("document-size-limit", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
        // Measured at 995 MB before the refusal. A problem response is about 300 bytes of text and about 5 KB of tree:
        // a JSON node has one parent, so each response holds its own copy of the content, and sharing the template
        // (built once per emit) does not reduce the allocation. The unfixed emit allocated 4.9 GB.
        Expect.That(
            allocated < 1536L * 1024 * 1024,
            $"the emit allocated {allocated} bytes before its refusal"
        );
    }

    /// <summary>
    /// One REST operation whose path is 8,000,000 characters (review finding N1, #173). The path key is charged once, and the
    /// composed path is a temporary checked against the budget, not added to it: the document holds about 8 MB and fits the
    /// 64 MiB budget.
    /// </summary>
    [Test]
    public void ALongPathIsChargedOnce()
    {
        var pattern = new string('p', 8_000_000);
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + "{ \"name\": \"op\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \""
            + pattern
            + "\", \"response\": \"string\" } ] } ] }";

        var (error, _) = EmitAndMeasure(catalog);

        Expect.That(
            error is null,
            error is null ? "" : $"the long path was refused: {error.Code}: {error.Message}"
        );
    }

    /// <summary>
    /// A closed type with a name of 150,000 characters, reached 300 times through one template's members (review S1, #173).
    /// Each reach finds the id by its structure and does not build it again: the id is built once, and each reference writes
    /// it. The document holds 300 references of 150,000 characters, which fits the budget.
    /// </summary>
    [Test]
    public void ReachingAClosedTypeAgainDoesNotBuildItsIdAgain()
    {
        const int Members = 300;
        var longName = new string('L', 150_000);
        var members = string.Join(
            ",",
            Enumerable
                .Range(0, Members)
                .Select(i => "{ \"name\": \"m" + i + "\", \"type\": \"Box<T>\" }")
        );
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [ "
            + "{ \"name\": \"Box\", \"entry\": \"object\", \"parameters\": [\"T\"], \"members\": [] }, "
            + "{ \"name\": \"Holder\", \"entry\": \"object\", \"parameters\": [\"T\"], \"members\": ["
            + members
            + "] }, "
            + "{ \"name\": \""
            + longName
            + "\", \"entry\": \"object\", \"members\": [] } ], "
            + "\"closedUses\": [ \"Holder<"
            + longName
            + ">\" ] }";

        var (error, allocated) = EmitAndMeasure(catalog);

        Expect.That(error is null, error is null ? "" : $"{error.Code}: {error.Message}");
        // The 300 references (each a 150,000-character string, held in the tree) and the writer's buffer allocate about
        // 257 MB. Building the id again at each reach adds one more 150,000-character string per reach, about 90 MB, so the
        // bound of 300 MB holds with the fix and fails without it.
        Expect.That(
            allocated < 300L * 1024 * 1024,
            $"the emit allocated {allocated} bytes; each reach built the id again"
        );
    }

    /// <summary>
    /// The text an operation writes beyond its values is charged before it is written, so a document that is too large
    /// for the budget is refused by the charge (<c>holds more than</c>), not by the writer's count at the end. Each test
    /// holds one kind of text and a budget it passes. Each fails without its charge: the writer then refuses with its own
    /// message (review S2, #173).
    /// </summary>
    [Test]
    public void SummaryAndDescriptionAreChargedBeforeTheyAreWritten()
    {
        var summary = new string('s', 5000);
        var catalog = UnaryCatalog(",\"summary\": \"" + summary + "\", \"description\": \"d\"");

        AssertChargeRefusal(catalog, budget: 2000);
    }

    [Test]
    public void ParametersAreChargedBeforeTheyAreWritten()
    {
        var description = new string('p', 5000);
        var catalog = UnaryCatalog(
            ", \"parameters\": [{ \"name\": \"id\", \"type\": \"string\", \"description\": \""
                + description
                + "\" }]"
        );

        AssertChargeRefusal(catalog, budget: 2000);
    }

    /// <summary>
    /// The transports of an operation are written in its extension: 2,000 transports of 12 bytes each are charged before the
    /// extension is written, so the budget refuses the extension alone (review S2, #173).
    /// </summary>
    [Test]
    public void TransportsAreChargedBeforeTheyAreWritten()
    {
        var transports = string.Join(",", Enumerable.Repeat("\"websocket\"", 2000));
        var catalog = UnaryCatalog(string.Empty)
            .Replace(
                "\"transports\": [\"rest\"]",
                "\"transports\": [" + transports + "]",
                StringComparison.Ordinal
            );

        AssertChargeRefusal(catalog, budget: 12_000);
    }

    /// <summary>
    /// The tag of the service is 5,011 bytes with its 5,000-character name (review S2, #173). The budget of 16,870 is at least
    /// the document without the tag (21,875 less 5,011, 16,864) and below the document without the service id in the
    /// operation's extension (21,875 less 5,000, 16,875), so only the tag's charge refuses.
    /// </summary>
    [Test]
    public void TagsAreChargedBeforeTheyAreWritten()
    {
        var id = new string('a', 5000);
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \""
            + id
            + "\", \"pattern\": \"svc\", \"operations\": [ { \"name\": \"op\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o\", \"response\": \"string\" } ] } ] }";

        AssertChargeRefusal(catalog, budget: 16_870);
    }

    /// <summary>
    /// An inline response of 100 nested lists (the parser admits 130 levels) is written twice, once for each of the two media
    /// types. The second copy is charged before it is made; the budget holds one copy and the rest of the document, not two
    /// copies (review S2, #173).
    /// </summary>
    [Test]
    public void SecondCopyOfAnInlineSchemaIsChargedBeforeItIsWritten()
    {
        var response =
            string.Concat(Enumerable.Repeat("list<", 100)) + "string" + new string('>', 100);
        var catalog = UnaryCatalog(string.Empty, response);

        AssertChargeRefusal(catalog, budget: 8_300);
    }

    /// <summary>
    /// The frames of a server stream are charged before the two frame media types are written (review N1, #173). The budget
    /// of 1,910 is below what the document needs with the frames (1,995) and above what it needs without them.
    /// </summary>
    [Test]
    public void FramesAreChargedBeforeTheyAreWritten()
    {
        var catalog = UnaryCatalog(string.Empty)
            .Replace(
                "\"shape\": \"unary\"",
                "\"shape\": \"server-stream\"",
                StringComparison.Ordinal
            );

        AssertChargeRefusal(catalog, budget: 1_910);
    }

    /// <summary>
    /// The composed path of a session-only operation is its session key, written in its extension (review S3, #173). A
    /// 5,000-character pattern makes the key 5,004 bytes. The budget of 10,070 is above the room the composed path needs
    /// (10,025) and below the document with the session key (10,118), so only that charge refuses.
    /// </summary>
    [Test]
    public void SessionKeysAreChargedBeforeTheyAreWritten()
    {
        var pattern = new string('p', 5000);
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + "{ \"name\": \"op\", \"shape\": \"duplex\", \"transports\": [\"websocket\"], \"pattern\": \""
            + pattern
            + "\", \"request\": \"string\", \"response\": \"string\" } ] } ] }";

        AssertChargeRefusal(catalog, budget: 10_070);
    }

    /// <summary>
    /// The shape of a session-only operation is written in its extension (review S3, #173). The document needs 127 bytes with
    /// the shape and 114 without it, and 122 without the session key, so the budget of 118 refuses only for the shape.
    /// </summary>
    [Test]
    public void ShapesAreChargedBeforeTheyAreWritten()
    {
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + "{ \"name\": \"op\", \"shape\": \"server-stream\", \"transports\": [\"websocket\"], \"pattern\": \"o\", \"response\": \"string\" } ] } ] }";

        AssertChargeRefusal(catalog, budget: 118);
    }

    /// <summary>
    /// The id of a hub is written in the extension of each of its operations (review S3, #173). The hub id is 5,000
    /// characters. The budget of 19,000 is below the document with the hub id (21,883) and above the document without its
    /// extension text (16,883).
    /// </summary>
    [Test]
    public void HubIdsAreChargedBeforeTheyAreWritten()
    {
        var catalog = HubCatalog("svc", new string('h', 5000));

        AssertChargeRefusal(catalog, budget: 19_000);
    }

    /// <summary>
    /// The id of a service is written in the extension of each operation of its hubs (review S3, #173). The service has no
    /// operations of its own, so its id is in no tag: it is 5,000 characters. The budget of 9,000 is below the document with
    /// the service id (11,881) and above the document without its extension text (6,881).
    /// </summary>
    [Test]
    public void ServiceIdsInHubsAreChargedBeforeTheyAreWritten()
    {
        var catalog = HubCatalog(new string('a', 5000), "h");

        AssertChargeRefusal(catalog, budget: 9_000);
    }

    /// <summary>
    /// Two operations that compose the same path are refused, not merged: the second would overwrite the first, and the
    /// catalog refuses the same route (review N3, #173; OT-CAT-070).
    /// </summary>
    [Test]
    public void ARepeatedPathIsRefusedAsDuplicatePath()
    {
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + "{ \"name\": \"a\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o\", \"response\": \"string\" }, "
            + "{ \"name\": \"b\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"PUT\", \"pattern\": \"o\", \"response\": \"string\" } ] } ] }";

        var (error, _) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Message.StartsWith("duplicate-path", StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
    }

    /// <summary>
    /// Two routes that differ only in the name of a parameter are one route template, so the second is refused as
    /// duplicate-path, as the catalog refuses it (OT-CAT-070). Before this check the emitter wrote them as two paths (review
    /// S1, #173).
    /// </summary>
    [Test]
    public void RoutesThatDifferOnlyInParameterNamesAreRefusedAsDuplicatePath()
    {
        var catalog =
            "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
            + "{ \"name\": \"a\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"x/{id}\", \"response\": \"string\" }, "
            + "{ \"name\": \"b\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"PUT\", \"pattern\": \"x/{noteId}\", \"response\": \"string\" } ] } ] }";

        var (error, _) = EmitAndMeasure(catalog);

        Expect.That(
            error is not null
                && error.Message.StartsWith("duplicate-path", StringComparison.Ordinal),
            error is null ? "the emitter wrote both paths" : $"{error.Code}: {error.Message}"
        );
    }

    // A catalog of one service with the given id, whose only operations are in one hub with the given id. The hub has one
    // unary REST GET operation, and the service has no operations of its own.
    private static string HubCatalog(string serviceId, string hubId) =>
        "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \""
        + serviceId
        + "\", \"pattern\": \"svc\", \"hubs\": [ { \"id\": \""
        + hubId
        + "\", \"pattern\": \"h\", \"operations\": [ { \"name\": \"op\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o\", \"response\": \"string\" } ] } ], \"operations\": [] } ] }";

    // A catalog of one unary REST GET operation on the service "svc", with extra members of the operation, and a response.
    private static string UnaryCatalog(string extra, string response = "string") =>
        "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1\" }, \"types\": [], \"services\": [ { \"id\": \"svc\", \"pattern\": \"svc\", \"operations\": [ "
        + "{ \"name\": \"op\", \"shape\": \"unary\", \"transports\": [\"rest\"], \"method\": \"GET\", \"pattern\": \"o\", \"response\": \""
        + response
        + "\""
        + extra
        + " } ] } ] }";

    // The emit refuses with the charge's own message for this budget, not the writer's: the charge refuses before the text
    // is written.
    private static void AssertChargeRefusal(string catalog, long budget)
    {
        OpenApiException? error = null;
        try
        {
            _ = OpenApiEmitter.EmitWithBudget(catalog, budget);
        }
        catch (OpenApiException e)
        {
            error = e;
        }

        var expected =
            "document-size-limit: the emitted document holds more than "
            + budget
            + " bytes of text";
        Expect.That(
            error is not null && error.Message.Contains(expected, StringComparison.Ordinal),
            error is null ? "the emitter wrote a document" : $"{error.Code}: {error.Message}"
        );
    }

    // The refusal of an emit, if it refuses, and the bytes the emit allocated on this thread: an emit that refuses early
    // allocates little, one that builds the text first and refuses after it allocates a great deal.
    private static (OpenApiException? Error, long Allocated) EmitAndMeasure(string catalog)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        OpenApiException? error = null;
        try
        {
            _ = OpenApiEmitter.Emit(catalog);
        }
        catch (OpenApiException e)
        {
            error = e;
        }

        return (error, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void CollectRefs(JsonNode? node, List<string> refs)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue refValue && refValue.TryGetValue<string>(out var target))
            {
                refs.Add(target);
            }

            foreach (var (_, child) in obj)
            {
                CollectRefs(child, refs);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                CollectRefs(child, refs);
            }
        }
    }
}
