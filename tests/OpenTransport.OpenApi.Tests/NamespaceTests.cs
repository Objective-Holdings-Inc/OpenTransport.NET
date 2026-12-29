// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// A catalog of format 1.1 (OT-CAT-097): component names are qualified. The input is the spec fixture
/// <c>conformance/catalog/namespaces.catalog.json</c>.
/// </summary>
internal sealed class NamespaceTests
{
    [Test]
    public void TwoTypesOfOneSimpleNameHaveOneSchemaEach()
    {
        var fixture = Path.Combine(
            SpecLocator.Find(),
            "conformance",
            "catalog",
            "namespaces.catalog.json"
        );
        var schemas = Workspace.Emit(File.ReadAllText(fixture))["components"]!["schemas"]!
            .AsObject()
            .Select(p => p.Key)
            .ToList();
        Expect.That(
            schemas.Contains("Contracts.Items.Item")
                && schemas.Contains("Contracts.Orders.Item")
                && !schemas.Contains("Item")
                && schemas.Contains("Problem"),
            string.Join(", ", schemas)
        );
    }

    [Test]
    [Arguments(
        """{ "format": "1.0", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "name": "A", "entry": "object", "members": [{ "name": "x", "type": "Contracts.Item", "position": 0 }] }], "services": [] }""",
        "dot in 1.0"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "Contracts", "name": "A", "entry": "object", "members": [{ "name": "x", "type": "..", "position": 0 }] }], "services": [] }""",
        "double dot in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "Contracts", "name": "A", "entry": "object", "members": [{ "name": "x", "type": "a..b", "position": 0 }] }], "services": [] }""",
        "empty segment in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "a/b", "name": "A", "entry": "object", "members": [] }], "services": [] }""",
        "invalid namespace"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "", "name": "A", "entry": "object", "members": [] }], "services": [] }""",
        "empty namespace"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "Contracts", "name": "A", "entry": "object", "members": [{ "name": "x", "type": "item", "position": 0 }] }], "services": [] }""",
        "unqualified unknown member type in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [{ "namespace": "Contracts", "name": "U", "entry": "union", "cases": [{ "id": "bad", "type": "a/b", "tag": 0 }], "members": [] }], "services": [] }""",
        "malformed union case type in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s/m", "hubs": [], "operations": [{ "name": "Get", "pattern": "g", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "item", "problems": [] }] }] }""",
        "unqualified unknown service response in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s/m", "hubs": [], "operations": [{ "name": "Post", "pattern": "p", "shape": "unary", "method": "POST", "transports": ["rest"], "parameters": [], "request": "Contracts.Missing", "response": "int32", "problems": [] }] }] }""",
        "unknown service request in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s/m", "hubs": [], "operations": [{ "name": "Get", "pattern": "g/{id}", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [{ "name": "id", "type": "Contracts.Missing" }], "response": "int32", "problems": [] }] }] }""",
        "unknown service parameter type in 1.1"
    )]
    [Arguments(
        """{ "format": "1.1", "info": { "title": "Bad", "version": "1.0" }, "types": [], "services": [{ "id": "s", "pattern": "v1", "mount": "s/m", "hubs": [{ "id": "h", "pattern": "h", "operations": [{ "name": "Get", "pattern": "g", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "Contracts.Missing", "problems": [] }] }], "operations": [] }] }""",
        "unknown hub operation response in 1.1"
    )]
    public void DirectEmitRefusesMalformedReferencesAndNamespaces(string catalog, string what)
    {
        var threw = false;
        try
        {
            _ = OpenApiEmitter.Emit(System.Text.Encoding.UTF8.GetBytes(catalog));
        }
        catch (OpenApiException)
        {
            threw = true;
        }

        Expect.That(threw, what + " was accepted by OpenApiEmitter.Emit");
    }
}
