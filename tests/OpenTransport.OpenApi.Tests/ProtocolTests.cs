// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Text.Json.Nodes;
using OpenTransport.OpenApi;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

internal sealed class ProtocolTests
{
    [Test]
    public void UnionMembersAreTheFirstLevelOfEveryCase()
    {
        var doc = Workspace.Emit(
            """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [
                {
                  "name": "Event",
                  "entry": "union",
                  "members": [
                    { "name": "source", "type": "uuid", "position": 0 },
                    { "name": "at", "type": "datetime", "position": 1 }
                  ],
                  "cases": [
                    { "id": "started", "type": "Started", "tag": 0 },
                    { "id": "stopped", "type": "Stopped", "tag": 1 }
                  ]
                },
                {
                  "name": "Started",
                  "entry": "object",
                  "parent": "Event",
                  "members": [{ "name": "reason", "type": "string", "position": 2 }]
                },
                {
                  "name": "Stopped",
                  "entry": "object",
                  "parent": "Event",
                  "members": []
                }
              ],
              "services": []
            }
            """
        );
        var started = doc["components"]!["schemas"]!["Started"]!.AsObject();
        Expect.That(
            string.Join(",", Names(started["x-opentransport-member-order"]))
                == "$type,source,at,reason",
            "Started member order"
        );
        Expect.That(
            started["properties"]!["$type"]!["const"]!.GetValue<string>() == "started",
            "$type"
        );
        Expect.That(started["properties"]!["source"] is not null, "union source");
        Expect.That(started["properties"]!["at"] is not null, "union at");
        Expect.That(started["properties"]!["reason"] is not null, "case reason");
        Expect.That(
            started["additionalProperties"]!.GetValue<bool>() == false,
            "additionalProperties"
        );
        var stopped = doc["components"]!["schemas"]!["Stopped"]!.AsObject();
        Expect.That(
            string.Join(",", Names(stopped["x-opentransport-member-order"])) == "$type,source,at",
            "Stopped member order"
        );
    }

    [Test]
    public void AbstractParentMembersAppearOnTheDerivedObject()
    {
        var doc = Workspace.Emit(
            """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [
                {
                  "name": "Animal",
                  "entry": "object",
                  "abstract": true,
                  "members": [{ "name": "name", "type": "string", "position": 0 }]
                },
                {
                  "name": "Dog",
                  "entry": "object",
                  "parent": "Animal",
                  "members": [{ "name": "breed", "type": "string", "position": 1 }]
                }
              ],
              "services": []
            }
            """
        );
        var dog = doc["components"]!["schemas"]!["Dog"]!.AsObject();
        Expect.That(
            string.Join(",", Names(dog["x-opentransport-member-order"])) == "name,breed",
            "Dog member order"
        );
        Expect.That(dog["properties"]!["name"] is not null, "parent name");
        Expect.That(dog["properties"]!["breed"] is not null, "own breed");
        Expect.That(dog["properties"]!["$type"] is null, "object parent is not a union");
        var animal = doc["components"]!["schemas"]!["Animal"]!.AsObject();
        Expect.That(
            string.Join(",", Names(animal["x-opentransport-member-order"])) == "name",
            "Animal own members"
        );
    }

    [Test]
    public void ClosedGenericParentMembersAreSubstitutedOntoTheDerivedObject()
    {
        var doc = Workspace.Emit(
            """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [
                {
                  "name": "Box",
                  "entry": "object",
                  "abstract": true,
                  "parameters": ["T"],
                  "members": [{ "name": "item", "type": "T", "position": 0 }]
                },
                {
                  "name": "Tagged",
                  "entry": "object",
                  "parent": "Box<string>",
                  "members": [{ "name": "tag", "type": "string", "position": 1 }]
                }
              ],
              "services": []
            }
            """
        );
        var tagged = doc["components"]!["schemas"]!["Tagged"]!.AsObject();
        Expect.That(
            string.Join(",", Names(tagged["x-opentransport-member-order"])) == "item,tag",
            "Tagged member order"
        );
        Expect.That(
            tagged["properties"]!["item"]!["type"]!.GetValue<string>() == "string",
            "item is string"
        );
        Expect.That(doc["components"]!["schemas"]!["Box_string"] is not null, "closed generic");
    }

    [Test]
    public void AnUnresolvedParentIsRefused()
    {
        try
        {
            _ = OpenApiEmitter.Emit(
                """
                {
                  "format": "1.0",
                  "info": { "title": "t", "version": "1.0" },
                  "types": [
                    {
                      "name": "Dog",
                      "entry": "object",
                      "parent": "Missing",
                      "members": []
                    }
                  ],
                  "services": []
                }
                """u8
            );
            throw new InvalidOperationException("unresolved parent was accepted");
        }
        catch (OpenApiException e)
        {
            Expect.That(e.Code == "invalid-catalog", e.Code);
            Expect.That(e.Message.Contains("Missing", StringComparison.Ordinal), e.Message);
        }
    }

    [Test]
    public void ProblemIsTheProtocolObject()
    {
        var doc = Workspace.Emit(Workspace.Golden("notes"));
        var problem = doc["components"]!["schemas"]!["Problem"]!.AsObject();
        var error = doc["components"]!["schemas"]!["ProblemError"]!.AsObject();
        Expect.That(
            string.Join(",", Names(problem["x-opentransport-member-order"]))
                == "detail,errors,status,title,type",
            "Problem order"
        );
        Expect.That(problem["additionalProperties"]!.GetValue<bool>() == false, "Problem closed");
        Expect.That(problem["properties"]!["instance"] is null, "no instance");
        Expect.That(problem["properties"]!["detail"]!["anyOf"] is JsonArray, "detail nullable");
        Expect.That(
            problem["properties"]!["errors"]!["items"]!["$ref"]!.GetValue<string>()
                == "#/components/schemas/ProblemError",
            "errors item"
        );
        var statuses = problem["properties"]!["status"]!["enum"]!
            .AsArray()
            .Select(n => n!.GetValue<int>())
            .ToArray();
        Expect.That(
            string.Join(",", statuses) == "400,401,403,404,405,409,413,422,429,500,503",
            "OT-SES-401"
        );
        Expect.That(
            string.Join(",", Names(error["x-opentransport-member-order"])) == "message,path",
            "ProblemError order"
        );
        Expect.That(
            error["additionalProperties"]!.GetValue<bool>() == false,
            "ProblemError closed"
        );
    }

    [Test]
    public void ACatalogProblemThatIsNotTheProtocolObjectIsRefused()
    {
        try
        {
            _ = OpenApiEmitter.Emit(
                """
                {
                  "format": "1.0",
                  "info": { "title": "t", "version": "1.0" },
                  "types": [
                    {
                      "name": "Problem",
                      "entry": "object",
                      "members": [{ "name": "code", "type": "string", "position": 0 }]
                    }
                  ],
                  "services": []
                }
                """u8
            );
            throw new InvalidOperationException("colliding Problem was accepted");
        }
        catch (OpenApiException e)
        {
            Expect.That(e.Code == "invalid-catalog", e.Code);
            Expect.That(e.Message.Contains("Problem", StringComparison.Ordinal), e.Message);
        }
    }

    [Test]
    public void ACatalogProblemThatIsTheProtocolObjectIsKept()
    {
        var doc = Workspace.Emit(
            """
            {
              "format": "1.0",
              "info": { "title": "t", "version": "1.0" },
              "types": [
                {
                  "name": "ProblemError",
                  "entry": "object",
                  "members": [
                    { "name": "message", "type": "string", "position": 0 },
                    { "name": "path", "type": "string", "position": 1 }
                  ]
                },
                {
                  "name": "Problem",
                  "entry": "object",
                  "members": [
                    { "name": "detail", "type": "nullable<string>", "position": 0 },
                    { "name": "errors", "type": "list<ProblemError>", "position": 1 },
                    { "name": "status", "type": "int32", "position": 2 },
                    { "name": "title", "type": "string", "position": 3 },
                    { "name": "type", "type": "string", "position": 4 }
                  ]
                }
              ],
              "services": []
            }
            """
        );
        var statuses = doc["components"]!["schemas"]!["Problem"]!["properties"]!["status"]!["enum"]!
            .AsArray()
            .Select(n => n!.GetValue<int>())
            .ToArray();
        Expect.That(statuses.Contains(400) && statuses.Contains(503), "protocol status enum");
    }

    private static string[] Names(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(n => n!.GetValue<string>())] : [];
}
