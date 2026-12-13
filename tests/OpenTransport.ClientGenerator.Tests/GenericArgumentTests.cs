// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// A closed use of a template may not take a collection as a type argument (OT-CAT-054, <c>generic-argument-is-collection</c>):
/// a generic record cannot know that its <c>T</c> is a list, so it could neither own nor compare it by its items (OT-WIRE-408).
/// The reader refuses it in every place a closed use is written.
/// </summary>
internal sealed class GenericArgumentTests
{
    private static string Catalog(string argument) =>
        $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Page", "entry": "object", "parameters": ["T"], "members": [ { "name": "items", "type": "list<T>", "position": 0 } ] },
                { "name": "Use", "entry": "object", "members": [ { "name": "page", "type": "{{argument}}", "position": 0 } ] } ],
              "services": [] }
            """;

    [Test]
    [Arguments("Page<list<uuid>>")]
    [Arguments("Page<map<int32>>")]
    [Arguments("Page<map<uuid,string>>")]
    [Arguments("Page<bytes>")]
    [Arguments("Page<nullable<list<int32>>>")]
    [Arguments("Page<nullable<bytes>>")]
    [Arguments("list<Page<list<string>>>")]
    [Arguments("nullable<Page<map<string>>>")]
    public void ACollectionAsATypeArgumentIsRefused(string expression)
    {
        var findings = Workspace.Findings(Catalog(expression));
        Expect.That(
            findings.SequenceEqual([("generic-argument-is-collection", "/types/1/members/0/type")]),
            expression + ": " + string.Join("; ", findings)
        );
    }

    [Test]
    [Arguments("Page<uuid>")]
    [Arguments("Page<nullable<int32>>")]
    [Arguments("Page<Use>")]
    [Arguments("list<Page<string>>")]
    [Arguments("Page<nullable<Use>>")]
    public void ANonCollectionTypeArgumentIsAccepted(string expression)
    {
        var findings = Workspace.Findings(Catalog(expression));
        Expect.That(findings.Count == 0, expression + ": " + string.Join("; ", findings));
    }

    [Test]
    public void ACollectionAsAParentArgumentIsRefusedToo()
    {
        const string catalog = """
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Env", "entry": "object", "abstract": true, "parameters": ["T"], "members": [ { "name": "payload", "type": "T", "position": 0 } ] },
                { "name": "Letter", "entry": "object", "parent": "Env<list<string>>", "members": [] } ],
              "services": [] }
            """;
        var findings = Workspace.Findings(catalog);
        Expect.That(
            findings.SequenceEqual([("generic-argument-is-collection", "/types/1/parent")]),
            string.Join("; ", findings)
        );
    }

    [Test]
    public void ANullableOfABareTypeParameterIsRefusedWhereverItOccurs()
    {
        const string catalog = """
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Box", "entry": "object", "parameters": ["T"], "members": [
                  { "name": "many", "type": "list<nullable<T>>", "position": 0 },
                  { "name": "maybe", "type": "nullable<T>", "position": 1 },
                  { "name": "maybeList", "type": "nullable<list<T>>", "position": 2 } ] } ],
              "services": [] }
            """;
        var findings = Workspace.Findings(catalog);
        Expect.That(
            findings.SequenceEqual([
                ("nullable-type-parameter", "/types/0/members/0/type"),
                ("nullable-type-parameter", "/types/0/members/1/type"),
            ]),
            string.Join("; ", findings)
        );
    }
}
