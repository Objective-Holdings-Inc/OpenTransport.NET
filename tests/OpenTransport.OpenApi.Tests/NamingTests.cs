// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// Schema names copied from the OpenEndpoints plan (sections 2.1 to 2.4): closed generics are
/// <c>Name_Arg_Arg</c> so merge can de-dupe DTOs by name.
/// </summary>
internal sealed class NamingTests
{
    [Test]
    public void ClosedGenericsMatchOpenEndpointsNameArgArg()
    {
        var doc = Workspace.Emit(Workspace.Golden("shapes"));
        var schemas = doc["components"]!["schemas"]!.AsObject();
        Expect.That(schemas["Page_Note"] is not null, "Page_Note");
        Expect.That(
            schemas["QueryResultDto_ContactDto_ContactFields"] is not null,
            "QueryResultDto_ContactDto_ContactFields"
        );
        Expect.That(schemas["PageOfNote"] is null, "OfAnd form is not written");
        Expect.That(
            schemas["Holder"]!["properties"]!["page"]!["$ref"]!.GetValue<string>()
                == "#/components/schemas/Page_Note",
            "member $ref"
        );
        Expect.That(
            schemas["Page_Note"]!["x-opentransport-generic"]!["args"]!.AsArray()[0]![
                "$ref"
            ]!.GetValue<string>() == "#/components/schemas/Note",
            "generic args"
        );
        var maybe = schemas["Holder"]!["properties"]!["maybe"]!.AsObject();
        Expect.That(maybe["anyOf"] is not null, "nullable is anyOf, not type union");
        Expect.That(maybe["type"] is null, "OpenEndpoints type-union nullable is not used");
    }
}
