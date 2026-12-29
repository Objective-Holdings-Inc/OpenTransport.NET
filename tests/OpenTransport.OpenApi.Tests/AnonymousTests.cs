// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// An operation the catalog marks anonymous (<c>security.anonymous</c>, OT-CAT-120) has the empty security requirement
/// <c>security: []</c> and no <c>x-roles</c>; every other operation keeps the bearer requirement (<c>session.md</c> 10.7).
/// </summary>
internal sealed class AnonymousTests
{
    private const string CATALOG = """
        {
          "format": "1.0",
          "info": { "title": "Anonymous", "version": "1.0" },
          "types": [],
          "services": [
            {
              "id": "members",
              "pattern": "members",
              "security": { "roles": ["User"] },
              "hubs": [
                {
                  "id": "account",
                  "pattern": "account",
                  "operations": [
                    { "name": "Profile", "pattern": "profile", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [] },
                    { "name": "Settings", "pattern": "settings", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [], "security": { "roles": ["Admin", "User"] } }
                  ]
                },
                {
                  "id": "welcome",
                  "pattern": "welcome",
                  "security": { "roles": [] },
                  "operations": [
                    { "name": "Hello", "pattern": "hello", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [], "security": { "roles": null } },
                    { "name": "Whoami", "pattern": "whoami", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [] }
                  ]
                }
              ],
              "operations": [
                { "name": "Health", "pattern": "health", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [], "security": { "roles": null } }
              ]
            },
            {
              "id": "open",
              "pattern": "open",
              "hubs": [],
              "operations": [
                { "name": "Ping", "pattern": "ping", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [], "security": { "roles": null } },
                { "name": "Status", "pattern": "status", "shape": "unary", "method": "GET", "transports": ["rest"], "parameters": [], "response": "string", "problems": [] }
              ]
            }
          ]
        }
        """;

    private static JsonObject Paths() => Workspace.Emit(CATALOG)["paths"]!.AsObject();

    [Test]
    public void AnAnonymousOperationHasTheEmptySecurityRequirementAndNoRoles()
    {
        var paths = Paths();
        foreach (var path in new[] { "/open/ping", "/members/welcome/hello", "/members/health" })
        {
            var operation = paths[path]!["get"]!.AsObject();
            Expect.That(
                operation["security"] is JsonArray { Count: 0 },
                path + ": " + operation["security"]?.ToJsonString()
            );
            Expect.That(operation["x-roles"] is null, path + " has x-roles");
        }
    }

    [Test]
    public void AnOperationThatIsNotMarkedKeepsTheBearerRequirement()
    {
        var paths = Paths();
        foreach (
            var path in new[]
            {
                "/open/status",
                "/members/welcome/whoami",
                "/members/account/profile",
                "/members/account/settings",
            }
        )
        {
            var security = paths[path]!["get"]!["security"]!.AsArray();
            Expect.That(
                security.Count == 1 && security[0]!.AsObject().ContainsKey("bearer"),
                path + ": " + security.ToJsonString()
            );
        }

        ExpectRoles(paths, "/open/status", []);
        ExpectRoles(paths, "/members/welcome/whoami", []);
        ExpectRoles(paths, "/members/account/profile", ["User"]);
        ExpectRoles(paths, "/members/account/settings", ["Admin", "User"]);
    }

    private static void ExpectRoles(JsonObject paths, string path, string[] expected)
    {
        var node = paths[path]!["get"]!["x-roles"];
        Expect.That(node is JsonArray, path + " missing x-roles");
        var actual = node!.AsArray().Select(r => r!.GetValue<string>()).ToArray();
        Expect.That(actual.SequenceEqual(expected), path + ": " + node.ToJsonString());
    }

    private static string Operation(string name, string security, string shape = "unary")
    {
        var transports = shape == "push" ? "\"websocket\"" : "\"rest\"";
        var method = shape == "push" ? string.Empty : ", \"method\": \"GET\"";
        return $$"""
            { "name": "{{name}}", "pattern": "op", "shape": "{{shape}}"{{method}}, "transports": [{{transports}}], "parameters": [], "response": "string", "problems": []{{security}} }
            """;
    }

    private static string Service(
        string serviceSecurity,
        string hubSecurity,
        string hubRecord,
        string operation,
        bool inHub = true
    )
    {
        var hub = inHub
            ? $$"""{ "id": "h", "pattern": "h"{{hubSecurity}}{{hubRecord}}, "operations": [{{operation}}] }"""
            : string.Empty;
        var own = inHub ? string.Empty : operation;
        return $$"""
            { "format": "1.0", "info": { "title": "T", "version": "1.0" }, "types": [], "services": [
              { "id": "s", "pattern": "s"{{serviceSecurity}}, "hubs": [{{hub}}], "operations": [{{own}}] } ] }
            """;
    }

    private const string MARKER = ", \"security\": { \"roles\": null }";

    private static string Marked(string shape = "unary") => Operation("Op", MARKER, shape);

    /// <summary>
    /// The emitter does not run the catalog check, so it must not read a document that says <c>security: []</c> for an
    /// operation the check refuses: each of these is refused with the code of the check, and nothing is written.
    /// </summary>
    [Test]
    public void AMarkerThatIsNotTheOneFormOrIsOutOfPlaceIsRefusedAndNothingIsWritten()
    {
        const string GATED = ", \"security\": { \"roles\": [\"Admin\"] }";
        const string RECORD = ", \"record\": { \"type\": \"Item\", \"patch\": \"ItemPatch\" }";
        var cases = new (string Label, string Catalog, string Code)[]
        {
            (
                "legacy anonymous true",
                Service("", "", "", Operation("Op", ", \"security\": { \"anonymous\": true }")),
                "schema"
            ),
            (
                "legacy anonymous false",
                Service("", "", "", Operation("Op", ", \"security\": { \"anonymous\": false }")),
                "schema"
            ),
            ("empty", Service("", "", "", Operation("Op", ", \"security\": {}")), "schema"),
            (
                "marker and roles",
                Service(
                    "",
                    "",
                    "",
                    Operation("Op", ", \"security\": { \"anonymous\": true, \"roles\": [] }")
                ),
                "schema"
            ),
            (
                "roles string on operation",
                Service("", "", "", Operation("Op", ", \"security\": { \"roles\": \"Admin\" }")),
                "schema"
            ),
            (
                "roles null item on operation",
                Service("", "", "", Operation("Op", ", \"security\": { \"roles\": [null] }")),
                "schema"
            ),
            (
                "roles false on operation",
                Service("", "", "", Operation("Op", ", \"security\": { \"roles\": false }")),
                "schema"
            ),
            (
                "bad role name on operation",
                Service("", "", "", Operation("Op", ", \"security\": { \"roles\": [\"1a\"] }")),
                "invalid-name"
            ),
            (
                "unsorted roles on operation",
                Service(
                    "",
                    "",
                    "",
                    Operation("Op", ", \"security\": { \"roles\": [\"User\", \"Admin\"] }")
                ),
                "roles-order"
            ),
            (
                "duplicate roles on operation",
                Service(
                    "",
                    "",
                    "",
                    Operation("Op", ", \"security\": { \"roles\": [\"Admin\", \"Admin\"] }")
                ),
                "schema"
            ),
            ("null", Service("", "", "", Operation("Op", ", \"security\": null")), "schema"),
            ("push", Service("", "", "", Marked("push")), "anonymous-on-push"),
            ("record hub", Service("", "", RECORD, Marked()), "anonymous-on-record"),
        };
        cases = [.. cases, .. MalformedGates(GATED)];
        var failures = new List<string>();
        foreach (var (label, catalog, code) in cases)
        {
            try
            {
                _ = Workspace.Emit(catalog);
                failures.Add(label + ": written");
            }
            catch (OpenApiException e)
            {
                if (e.Code != code)
                {
                    failures.Add($"{label}: {e.Code} instead of {code}");
                }
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }

    private static string Security(string body) => ", \"security\": " + body;

    /// <summary>
    /// A gate that is written wrongly must not be read as no gate: a security that is not an object whose only key is
    /// <c>roles</c>, holding an array of non-empty strings, and a record that is not an object, are refused whether or
    /// not the operation is marked. Repeated keys are not JSON the emitter reads.
    /// </summary>
    private static IEnumerable<(string Label, string Catalog, string Code)> MalformedGates(
        string gated
    )
    {
        var badGates = new (string Label, string Gate, string Code)[]
        {
            ("array in roles", "{ \"roles\": [[\"Admin\"]] }", "schema"),
            ("object in roles", "{ \"roles\": [{ \"x\": \"Admin\" }] }", "schema"),
            ("null in roles", "{ \"roles\": [null] }", "schema"),
            ("roles null", "{ \"roles\": null }", "schema"),
            ("empty role", "{ \"roles\": [\"\"] }", "invalid-name"),
            ("repeated role", "{ \"roles\": [\"Admin\", \"Admin\"] }", "schema"),
            ("unsorted roles", "{ \"roles\": [\"User\", \"Admin\"] }", "roles-order"),
            ("role that is not a name", "{ \"roles\": [\"1a\"] }", "invalid-name"),
            ("roles a string", "{ \"roles\": \"Admin\" }", "schema"),
            ("Roles in another case", "{ \"Roles\": [\"Admin\"] }", "schema"),
            ("no roles key", "{}", "schema"),
            ("an anonymous key", "{ \"roles\": [], \"anonymous\": true }", "schema"),
            ("another key", "{ \"roles\": [\"Admin\"], \"x\": 1 }", "schema"),
            ("an array", "[]", "schema"),
            ("null", "null", "schema"),
        };
        foreach (var (label, gate, code) in badGates)
        {
            // under a service whose gate is fine, the hub's malformed gate must not beat it as an empty one
            yield return (
                "hub " + label + ", marked",
                Service(gated, Security(gate), "", Marked()),
                code
            );
            yield return (
                "hub " + label + ", not marked",
                Service("", Security(gate), "", Operation("Op", "")),
                code
            );
            yield return (
                "service " + label + ", marked",
                Service(Security(gate), "", "", Marked()),
                code
            );
            yield return (
                "service " + label + ", not marked",
                Service(Security(gate), "", "", Operation("Op", ""), inHub: false),
                code
            );
        }

        foreach (
            var (label, record) in new[]
            {
                ("null", "null"),
                ("a string", "\"x\""),
                ("an array", "[]"),
                ("empty", "{}"),
                ("no patch", "{ \"type\": \"Item\" }"),
                ("another key", "{ \"type\": \"Item\", \"patch\": \"ItemPatch\", \"x\": 1 }"),
                ("type not a name", "{ \"type\": \"item\", \"patch\": \"ItemPatch\" }"),
            }
        )
        {
            yield return (
                "record " + label,
                Service("", "", ", \"record\": " + record, Marked()),
                "schema"
            );
        }

        yield return (
            "repeated anonymous key",
            Service("", "", "", Operation("Op", Security("{ \"roles\": [], \"roles\": null }"))),
            "invalid-catalog"
        );
        yield return (
            "repeated roles key",
            Service(
                Security("{ \"roles\": [\"Admin\"], \"roles\": [] }"),
                "",
                "",
                Marked(),
                inHub: false
            ),
            "invalid-catalog"
        );
    }

    /// <summary>The marker on an operation with no role gate, and under a hub that lifts the gate of its service.</summary>
    [Test]
    public void AMarkedOperationWithNoEffectiveRolesIsWrittenWithTheEmptyRequirement()
    {
        const string GATED = ", \"security\": { \"roles\": [\"Admin\"] }";
        const string LIFTED = ", \"security\": { \"roles\": [] }";
        foreach (
            var catalog in new[]
            {
                Service("", "", "", Marked(), inHub: false),
                Service("", "", "", Marked()),
                Service(GATED, LIFTED, "", Marked()),
                Service(GATED, "", "", Marked(), inHub: false),
                Service(GATED, "", "", Marked()),
                Service("", GATED, "", Marked()),
                Service(LIFTED, GATED, "", Marked()),
            }
        )
        {
            var paths = Workspace.Emit(catalog)["paths"]!.AsObject();
            var operation = paths.Select(p => p.Value!["get"]!.AsObject()).Single();
            Expect.That(
                operation["security"] is JsonArray { Count: 0 } && operation["x-roles"] is null,
                operation.ToJsonString()
            );
        }
    }

    /// <summary>
    /// The spec fixture <c>conformance/catalog/anonymous.catalog.json</c>: <c>security: []</c> on exactly the REST
    /// operations it marks and the bearer requirement on every other REST operation.
    /// </summary>
    [Test]
    public void TheSpecFixtureHasTheEmptyRequirementOnExactlyTheMarkedRestOperations()
    {
        var catalog = File.ReadAllText(
            Path.Combine(SpecLocator.Find(), "conformance", "catalog", "anonymous.catalog.json")
        );
        var paths = Workspace.Emit(catalog)["paths"]!.AsObject();
        var open = new List<string>();
        var bearer = new List<string>();
        foreach (var (path, item) in paths)
        {
            foreach (var (method, node) in item!.AsObject())
            {
                if (method is not ("get" or "post"))
                {
                    continue;
                }

                var security = node!["security"]!.AsArray();
                (security.Count == 0 ? open : bearer).Add(method + " " + path);
            }
        }

        var expectedOpen = new[]
        {
            "get /members/health",
            "get /members/welcome/hello",
            "get /public/ping",
            "post /public/lobby/upload",
            "post /public/lobby/watch",
            "post /public/register",
        };
        var expectedBearer = new[]
        {
            "get /members/account/profile",
            "get /members/account/settings",
            "get /members/welcome/whoami",
            "get /public/status",
        };
        Expect.That(
            open.Order(StringComparer.Ordinal).SequenceEqual(expectedOpen),
            string.Join(", ", open)
        );
        Expect.That(
            bearer.Order(StringComparer.Ordinal).SequenceEqual(expectedBearer),
            string.Join(", ", bearer)
        );
    }
}
