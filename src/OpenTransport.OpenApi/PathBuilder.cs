// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

internal sealed class PathBuilder
{
    private static readonly int[] ImpliedProblems = [400, 401, 403, 404, 413, 429, 500];

    private readonly Catalog _catalog;
    private readonly SchemaBuilder _schemas;

    public PathBuilder(Catalog catalog, SchemaBuilder schemas)
    {
        _catalog = catalog;
        _schemas = schemas;
    }

    public JsonObject Paths()
    {
        var paths = new JsonObject();
        foreach (var service in _catalog.Services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            foreach (var op in service.Operations)
            {
                Add(paths, service, hub: null, op);
            }

            foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
            {
                foreach (var op in hub.Operations)
                {
                    Add(paths, service, hub, op);
                }
            }
        }

        return Nodes.Sorted(paths);
    }

    // A hub with no written operation gets no tag. That is a choice of this emitter: session.md 10.7 says only that such
    // an operation is not written to the document.
    public JsonArray Tags()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var service in _catalog.Services)
        {
            if (service.Operations.Count > 0)
            {
                names.Add(service.Id);
            }

            foreach (var hub in service.Hubs)
            {
                if (hub.Operations.Any(op => IsWritten(hub, op)))
                {
                    names.Add(hub.Id);
                }
            }
        }

        var tags = new JsonArray();
        foreach (var name in names)
        {
            Nodes.Push(tags, Nodes.Obj(("name", JsonValue.Create(name))));
        }

        return tags;
    }

    /// <summary>
    /// A unary, server-stream or client-stream operation of a hub that lists the session pair only has no REST route and is
    /// not in the document (OT-CAT-061, session.md 10.7); every other operation is, a duplex and a push as an extension.
    /// An operation outside a hub (<paramref name="hub"/> null) is always written. The catalog check refuses a service-level
    /// <c>unary</c>, <c>server-stream</c> or <c>client-stream</c> that omits <c>rest</c>, and a <c>push</c> outside a hub, so
    /// only a <c>duplex</c> can be session-only there, and it is written as an <c>x-opentransport</c> extension.
    /// </summary>
    private static bool IsWritten(CatalogHub? hub, CatalogOperation op) =>
        hub is null
        || op.Shape is "duplex" or "push"
        || op.Transports.Contains("rest", StringComparer.Ordinal);

    private void Add(JsonObject paths, CatalogService service, CatalogHub? hub, CatalogOperation op)
    {
        if (!IsWritten(hub, op))
        {
            return;
        }

        var projected = op.Transports.Contains("rest", StringComparer.Ordinal);

        var composed = CatalogPaths.Join(service.Pattern, hub?.Pattern, op.Pattern);
        var path = "/" + composed;
        var item = paths[path] as JsonObject ?? new JsonObject();
        var parameters = PathParameters(op);
        if (parameters.Count > 0)
        {
            item["parameters"] = parameters;
        }

        if (projected)
        {
            item[HttpMethod(op.Method!)] = Operation(service, hub, op, composed);
        }
        else
        {
            item["x-opentransport"] = Extension(service, hub, op, composed, sessionKey: true);
        }

        paths[path] = item;
    }

    private JsonArray PathParameters(CatalogOperation op)
    {
        var array = new JsonArray();
        foreach (var parameter in op.Parameters)
        {
            Nodes.Push(
                array,
                Nodes.Obj(
                    ("name", JsonValue.Create(parameter.Name)),
                    ("in", JsonValue.Create("path")),
                    ("required", JsonValue.Create(true)),
                    ("schema", _schemas.SchemaOf(parameter.Type)),
                    (
                        "description",
                        parameter.Description is null
                            ? null
                            : JsonValue.Create(parameter.Description)
                    )
                )
            );
        }

        return array;
    }

    private JsonObject Operation(
        CatalogService service,
        CatalogHub? hub,
        CatalogOperation op,
        string composed
    )
    {
        var operationId = hub is null
            ? SchemaNamer.Pascal(service.Id) + "_" + op.Name
            : SchemaNamer.Pascal(service.Id) + "_" + SchemaNamer.Pascal(hub.Id) + "_" + op.Name;
        var tag = hub?.Id ?? service.Id;
        JsonArray? rolesNode = null;
        if (op.Roles is { } roles)
        {
            rolesNode = new JsonArray();
            foreach (var role in roles)
            {
                Nodes.Push(rolesNode, JsonValue.Create(role));
            }
        }

        var body = Nodes.Obj(
            ("operationId", JsonValue.Create(operationId)),
            ("tags", Nodes.Arr(JsonValue.Create(tag))),
            ("summary", op.Summary is null ? null : JsonValue.Create(op.Summary)),
            ("description", op.Description is null ? null : JsonValue.Create(op.Description)),
            ("deprecated", op.Obsolete ? JsonValue.Create(true) : null),
            ("requestBody", RequestBody(op)),
            ("responses", Responses(op)),
            // session.md 10.7: three-state projection of effective security.roles:
            // null -> security: [], no x-roles; non-empty -> bearer + x-roles: [...]; [] (deny-all) -> bearer + x-roles: [].
            (
                "security",
                op.Roles is null
                    ? new JsonArray()
                    : Nodes.Arr(Nodes.Obj(("bearer", new JsonArray())))
            ),
            ("x-roles", rolesNode),
            ("x-opentransport", Extension(service, hub, op, composed, sessionKey: false))
        );
        return body;
    }

    private JsonObject? RequestBody(CatalogOperation op)
    {
        if (op.Method is "GET" or "DELETE")
        {
            return null;
        }

        if (op.Shape == "client-stream")
        {
            return Nodes.Obj(
                ("required", JsonValue.Create(true)),
                ("content", FramesContent(op.Request!))
            );
        }

        if (op.Request is null)
        {
            return null;
        }

        return Nodes.Obj(
            ("required", JsonValue.Create(true)),
            ("content", ValueContent(op.Request))
        );
    }

    private JsonObject Responses(CatalogOperation op)
    {
        var successContent =
            op.Shape == "server-stream" ? FramesContent(op.Response) : ValueContent(op.Response);
        var responses = new JsonObject
        {
            ["200"] = Nodes.Obj(
                ("description", JsonValue.Create("success")),
                ("content", successContent)
            ),
        };
        var statuses = new SortedSet<int>(ImpliedProblems);
        foreach (var status in op.Problems)
        {
            statuses.Add(status);
        }

        var problem = Nodes.Obj(("$ref", JsonValue.Create("#/components/schemas/Problem")));
        var problemContent = Nodes.Obj(
            ("application/problem+json", Nodes.Obj(("schema", problem.DeepClone()))),
            ("application/problem+msgpack", Nodes.Obj(("schema", problem.DeepClone())))
        );
        foreach (var status in statuses)
        {
            responses[status.ToString(CultureInfo.InvariantCulture)] = Nodes.Obj(
                ("description", JsonValue.Create("problem " + status)),
                ("content", problemContent.DeepClone())
            );
        }

        return Nodes.Sorted(responses);
    }

    private JsonObject ValueContent(TypeExpr type)
    {
        var schema = _schemas.SchemaOf(type);
        return Nodes.Obj(
            ("application/json", Nodes.Obj(("schema", schema.DeepClone()))),
            ("application/msgpack", Nodes.Obj(("schema", schema.DeepClone())))
        );
    }

    private JsonObject FramesContent(TypeExpr item)
    {
        var schema = _schemas.SchemaOf(item);
        JsonObject Media() =>
            Nodes.Obj(("x-opentransport-frames", Nodes.Obj(("item", schema.DeepClone()))));
        return Nodes.Obj(
            ("application/vnd.opentransport.json-frames", Media()),
            ("application/vnd.opentransport.msgpack-frames", Media())
        );
    }

    private static JsonObject Extension(
        CatalogService service,
        CatalogHub? hub,
        CatalogOperation op,
        string composed,
        bool sessionKey
    )
    {
        var transports = new JsonArray();
        foreach (var t in op.Transports)
        {
            Nodes.Push(transports, JsonValue.Create(t));
        }

        return Nodes.Obj(
            ("shape", JsonValue.Create(op.Shape)),
            ("transports", transports),
            ("hub", hub is null ? null : JsonValue.Create(hub.Id)),
            ("sessionKey", sessionKey ? JsonValue.Create(composed) : null),
            ("service", JsonValue.Create(service.Id))
        );
    }

    private static string HttpMethod(string method) =>
        method switch
        {
            "GET" => "get",
            "PUT" => "put",
            "POST" => "post",
            "DELETE" => "delete",
            "PATCH" => "patch",
            "HEAD" => "head",
            "OPTIONS" => "options",
            "TRACE" => "trace",
            "QUERY" => "query",
            _ => throw new OpenApiException(
                "invalid-catalog",
                "unsupported HTTP method '" + method + "'"
            ),
        };
}
