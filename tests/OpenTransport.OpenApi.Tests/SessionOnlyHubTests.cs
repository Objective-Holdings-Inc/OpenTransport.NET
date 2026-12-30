// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// A <c>unary</c>, <c>server-stream</c> or <c>client-stream</c> operation of a hub that lists the session pair only
/// (OT-CAT-061) is not exposed as REST, so the document does not name it (<c>session.md</c> 10.7); a <c>duplex</c> keeps its
/// <c>x-opentransport</c> entry and an operation that also lists <c>rest</c> is written as ever. The input is the spec fixture
/// <c>conformance/catalog/session-only-hub.catalog.json</c>.
/// </summary>
internal sealed class SessionOnlyHubTests
{
    private static string SpecFixture() =>
        Path.Combine(SpecLocator.Find(), "conformance", "catalog", "session-only-hub.catalog.json");

    private static JsonObject Paths() =>
        Workspace.Emit(File.ReadAllText(SpecFixture()))["paths"]!.AsObject();

    private static string[] Tags(JsonNode document) =>
        [
            .. document["tags"]!
                .AsArray()
                .Select(t => t!["name"]!.GetValue<string>())
                .Order(StringComparer.Ordinal),
        ];

    [Test]
    public void TheDocumentHoldsExactlyTheRestOperationsAndTheDuplex()
    {
        var paths = Paths().Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();
        Expect.That(
            paths.SequenceEqual([
                "/v1/health",
                "/v1/readings/total",
                "/v1/readings/watch",
                "/v1/status",
            ]),
            string.Join(", ", paths)
        );
    }

    [Test]
    public void ASessionOnlyUnaryServerStreamAndClientStreamOfAHubAreNotWritten()
    {
        var paths = Paths();
        foreach (var path in new[] { "follow", "latest", "submit" })
        {
            Expect.That(paths["/v1/readings/" + path] is null, "/v1/readings/" + path);
        }
    }

    [Test]
    public void AHubWithNothingWrittenHasNoTagAndTheHubWithARestOperationHasOne()
    {
        var tags = Tags(Workspace.Emit(File.ReadAllText(SpecFixture())));
        Expect.That(tags.SequenceEqual(["meters", "readings"]), string.Join(", ", tags));

        const string catalog = """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [{ "name": "Reading", "entry": "object", "members": [] }],
              "services": [
                {
                  "id": "meters",
                  "pattern": "v1",
                  "mount": "meters/session",
                  "hubs": [
                    {
                      "id": "readings",
                      "pattern": "readings",
                      "operations": [
                        {
                          "name": "Latest",
                          "pattern": "latest",
                          "shape": "unary",
                          "transports": ["websocket", "webtransport"],
                          "parameters": [],
                          "response": "Reading",
                          "problems": []
                        }
                      ]
                    }
                  ],
                  "operations": []
                }
              ]
            }
            """;
        var document = Workspace.Emit(catalog);
        Expect.That(document["paths"]!.AsObject().Count == 0, "a path was written");
        Expect.That(document["tags"] is null, "a hub with nothing written is tagged");
    }

    [Test]
    public void TheDuplexOfTheHubKeepsItsExtensionAndTheRestOperationItsMethod()
    {
        var paths = Paths();
        var watch = paths["/v1/readings/watch"]!.AsObject();
        Expect.That(watch["get"] is null && watch["post"] is null, "duplex has no method");
        Expect.That(
            watch["x-opentransport"]!["sessionKey"]!.GetValue<string>() == "v1/readings/watch"
                && watch["x-opentransport"]!["shape"]!.GetValue<string>() == "duplex",
            watch.ToJsonString()
        );
        Expect.That(
            paths["/v1/readings/total"]!["get"]!["operationId"]!.GetValue<string>()
                == "Meters_Readings_Total",
            "operation that lists rest"
        );
    }

    /// <summary>
    /// A service-level session-only <c>unary</c> is refused by the catalog check before <c>emit-openapi</c> calls the
    /// emitter, but if it reaches <c>OpenApiEmitter.Emit</c> directly it is still projected as an
    /// <c>x-opentransport</c> extension because <c>IsWritten</c> omits only hub operations (#108).
    /// </summary>
    [Test]
    public void AServiceLevelSessionOnlyUnaryReachingTheEmitterIsWrittenAsAnExtension()
    {
        const string catalog = """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [{ "name": "Reading", "entry": "object", "members": [] }],
              "services": [
                {
                  "id": "meters",
                  "pattern": "v1",
                  "mount": "meters/session",
                  "hubs": [],
                  "operations": [
                    {
                      "name": "Latest",
                      "pattern": "latest",
                      "shape": "unary",
                      "transports": ["websocket", "webtransport"],
                      "parameters": [],
                      "response": "Reading",
                      "problems": []
                    }
                  ]
                }
              ]
            }
            """;
        var document = Workspace.Emit(catalog);
        var latest = document["paths"]!["/v1/latest"]!.AsObject();
        Expect.That(latest["get"] is null && latest["post"] is null, latest.ToJsonString());
        Expect.That(
            latest["x-opentransport"]!["sessionKey"]!.GetValue<string>() == "v1/latest"
                && latest["x-opentransport"]!["shape"]!.GetValue<string>() == "unary",
            latest.ToJsonString()
        );
    }
}
