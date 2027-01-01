// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenTransport.OpenApi;

internal sealed partial class PathBuilder
{
    private static readonly int[] ImpliedProblems = [400, 401, 403, 404, 413, 429, 500, 503];

    // The compact JSON each written node costs beyond its values: the keys, quotes, colons, commas and fixed literals the
    // emitter writes for it. A value's text is charged with it, before the value is built or copied (#173).
    private static readonly long TagBytes = Utf8("{\"name\":\"\"}");
    private static readonly long OperationBytes = Utf8(
        "{\"operationId\":\"\",\"tags\":[\"\"],\"responses\":{},\"security\":[],\"x-opentransport\":{}}"
    );
    private static readonly long BearerBytes = Utf8("\"security\":[{\"bearer\":[]}],");
    private static readonly long XRolesBytes = Utf8("\"x-roles\":[],");
    private static readonly long DeprecatedBytes = Utf8("\"deprecated\":true,");
    private static readonly long ExtensionBytes = Utf8(
        "{\"shape\":\"\",\"transports\":[],\"hub\":null,\"sessionKey\":null,\"service\":\"\"}"
    );
    private static readonly long ParameterBytes = Utf8(
        "{\"name\":\"\",\"in\":\"path\",\"required\":true,\"schema\":,\"description\":\"\"}"
    );
    private static readonly long RequestBodyBytes = Utf8("{\"required\":true,\"content\":}");
    private static readonly long SuccessBytes = Utf8(
        "\"200\":{\"description\":\"success\",\"content\":}"
    );
    private static readonly long ProblemBytes = Utf8(
        "\"\":{\"description\":\"problem \",\"content\":{\"application/problem+json\":{\"schema\":{\"$ref\":\"#/components/schemas/Problem\"}},\"application/problem+msgpack\":{\"schema\":{\"$ref\":\"#/components/schemas/Problem\"}}}}"
    );
    private static readonly long ContentBytes = Utf8(
        "{\"application/json\":{\"schema\":},\"application/msgpack\":{\"schema\":}}"
    );
    private static readonly long FramesBytes = Utf8(
        "{\"application/vnd.opentransport.json-frames\":{\"x-opentransport-frames\":{\"item\":}},\"application/vnd.opentransport.msgpack-frames\":{\"x-opentransport-frames\":{\"item\":}}}"
    );

    private readonly Catalog _catalog;
    private readonly SchemaBuilder _schemas;

    // The route templates of the operations written so far, with their parameter names removed (RouteKey.Normalize in
    // OpenTransport.ClientGenerator, which this project does not reference).
    private readonly HashSet<string> _routes = new(StringComparer.Ordinal);

    // The content of a problem response, built once for the emit: each response is written with its own copy of it, since
    // a JSON node has one parent (review N4, #173).
    private readonly JsonObject _problemContent = Nodes.Obj(
        (
            "application/problem+json",
            Nodes.Obj(
                ("schema", Nodes.Obj(("$ref", JsonValue.Create("#/components/schemas/Problem"))))
            )
        ),
        (
            "application/problem+msgpack",
            Nodes.Obj(
                ("schema", Nodes.Obj(("$ref", JsonValue.Create("#/components/schemas/Problem"))))
            )
        )
    );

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
            _schemas.Charge(TagBytes + Utf8(name));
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

        // The composed path and the path with its slash are temporaries, built from the patterns: their length is checked
        // against the budget that is left before either is built.
        var patterns =
            (long)(service.Pattern?.Length ?? 0)
            + (hub?.Pattern?.Length ?? 0)
            + op.Pattern.Length
            + 2L;
        _schemas.CheckRoom(2 * patterns + 1);
        var composed = CatalogPaths.Join(service.Pattern, hub?.Pattern, op.Pattern);
        var path = "/" + composed;

        // Two operations whose composed paths are one route template are refused, as the catalog refuses them (OT-CAT-070):
        // the parameter names do not tell routes apart, and one operation would overwrite the other.
        if (!_routes.Add(ParameterName().Replace(path, "{}")))
        {
            throw new OpenApiException(
                "invalid-catalog",
                "duplicate-path: the composed path '"
                    + path
                    + "' is written by more than one operation (OT-CAT-070)"
            );
        }

        // The document keeps the path key, and the composed path as the session key of a session-only operation: both are
        // charged before they are written.
        _schemas.Charge(
            Utf8(path) + 4 + (projected ? 0 : ExtensionText(service, hub, op, sessionKey: composed))
        );

        var item = new JsonObject();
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
            _schemas.Charge(ParameterBytes + Utf8(parameter.Name) + Utf8(parameter.Description));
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
        // Each operation copies its service's id into its operation id, so the id is charged before it is built (#173).
        _schemas.Charge(service.Id.Length + (hub?.Id.Length ?? 0) + op.Name.Length + 2);
        var operationId = hub is null
            ? SchemaNamer.Pascal(service.Id) + "_" + op.Name
            : SchemaNamer.Pascal(service.Id) + "_" + SchemaNamer.Pascal(hub.Id) + "_" + op.Name;
        var tag = hub?.Id ?? service.Id;

        // The operation's own text, and each inherited role it copies, is charged before any of it is built: a service with
        // many roles and many operations would otherwise copy the roles once per operation (review finding S2, #173).
        var roles = op.Roles;
        _schemas.Charge(
            OperationBytes
                + Utf8(tag)
                + (op.Summary is null ? 0 : KeyValue("summary", op.Summary))
                + (op.Description is null ? 0 : KeyValue("description", op.Description))
                + (op.Obsolete ? DeprecatedBytes : 0)
                + (roles is null ? 0 : BearerBytes + XRolesBytes + roles.Sum(r => Utf8(r) + 3))
                + ExtensionText(service, hub, op, sessionKey: null)
        );
        JsonArray? rolesNode = null;
        if (roles is not null)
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

        if (op.Shape is "client-stream" or "file-upload")
        {
            _schemas.Charge(RequestBodyBytes);
            var content =
                op.Shape == "file-upload" ? FileUploadFramesContent() : FramesContent(op.Request!);
            return Nodes.Obj(("required", JsonValue.Create(true)), ("content", content));
        }

        if (op.Request is null)
        {
            return null;
        }

        _schemas.Charge(RequestBodyBytes);
        return Nodes.Obj(
            ("required", JsonValue.Create(true)),
            ("content", ValueContent(op.Request))
        );
    }

    private JsonObject Responses(CatalogOperation op)
    {
        var successContent = op.Shape switch
        {
            "server-stream" => FramesContent(op.Response!),
            "file-download" => FileDownloadContent(op.File!),
            _ => ValueContent(op.Response!),
        };
        _schemas.Charge(SuccessBytes);
        var successResponse =
            op.Shape == "file-download"
                ? Nodes.Obj(
                    ("description", JsonValue.Create("success")),
                    ("headers", FileDownloadHeaders()),
                    ("content", successContent)
                )
                : Nodes.Obj(
                    ("description", JsonValue.Create("success")),
                    ("content", successContent)
                );
        var responses = new JsonObject { ["200"] = successResponse };
        var statuses = new SortedSet<int>(ImpliedProblems);
        foreach (var status in op.Problems)
        {
            statuses.Add(status);
        }

        foreach (var status in statuses)
        {
            // Each response is a key and a description holding the status, and two copies of the problem content.
            var text = status.ToString(CultureInfo.InvariantCulture);
            _schemas.Charge(ProblemBytes + 2 * text.Length);
            responses[text] = Nodes.Obj(
                ("description", JsonValue.Create("problem " + status)),
                ("content", _problemContent.DeepClone())
            );
        }

        return Nodes.Sorted(responses);
    }

    private JsonObject ValueContent(TypeExpr type)
    {
        _schemas.Charge(ContentBytes);
        var schema = _schemas.SchemaWrittenTwice(type);
        return Nodes.Obj(
            ("application/json", Nodes.Obj(("schema", schema.DeepClone()))),
            ("application/msgpack", Nodes.Obj(("schema", schema.DeepClone())))
        );
    }

    private JsonObject FramesContent(TypeExpr item)
    {
        _schemas.Charge(FramesBytes);
        var schema = _schemas.SchemaWrittenTwice(item);
        return FramesContentFromSchema(schema);
    }

    private JsonObject FileUploadFramesContent()
    {
        _schemas.Charge(FramesBytes);
        return FramesContentFromSchema(FilePartSchema());
    }

    private static JsonObject FramesContentFromSchema(JsonNode schema)
    {
        JsonObject Media() =>
            Nodes.Obj(("x-opentransport-frames", Nodes.Obj(("item", schema.DeepClone()))));
        return Nodes.Obj(
            ("application/vnd.opentransport.json-frames", Media()),
            ("application/vnd.opentransport.msgpack-frames", Media())
        );
    }

    // The text an extension writes: its fixed keys, its shape, transports, hub and service ids, and the session key.
    private static long ExtensionText(
        CatalogService service,
        CatalogHub? hub,
        CatalogOperation op,
        string? sessionKey
    ) =>
        ExtensionBytes
        + Utf8(op.Shape)
        + op.Transports.Sum(t => Utf8(t) + 3)
        + Utf8(hub?.Id)
        + Utf8(service.Id)
        + Utf8(sessionKey);

    private static JsonObject FileDownloadContent(CatalogFile file)
    {
        var content = new JsonObject();
        foreach (var mediaType in file.MediaTypes)
        {
            content[mediaType] = Nodes.Obj(
                (
                    "schema",
                    Nodes.Obj(
                        ("type", JsonValue.Create("string")),
                        ("contentMediaType", JsonValue.Create(mediaType))
                    )
                )
            );
        }

        return Nodes.Sorted(content);
    }

    private static JsonObject FileDownloadHeaders() =>
        Nodes.Obj(
            (
                "Cache-Control",
                Nodes.Obj(("schema", Nodes.Obj(("type", JsonValue.Create("string")))))
            ),
            (
                "Content-Disposition",
                Nodes.Obj(("schema", Nodes.Obj(("type", JsonValue.Create("string")))))
            ),
            (
                "Referrer-Policy",
                Nodes.Obj(("schema", Nodes.Obj(("type", JsonValue.Create("string")))))
            ),
            (
                "X-Content-Type-Options",
                Nodes.Obj(("schema", Nodes.Obj(("type", JsonValue.Create("string")))))
            )
        );

    private static JsonObject FilePartSchema() =>
        Nodes.Obj(
            (
                "oneOf",
                Nodes.Arr(
                    Nodes.Obj(
                        ("type", JsonValue.Create("object")),
                        (
                            "required",
                            Nodes.Arr(JsonValue.Create("$type"), JsonValue.Create("data"))
                        ),
                        (
                            "properties",
                            Nodes.Obj(
                                ("$type", Nodes.Obj(("const", JsonValue.Create("chunk")))),
                                (
                                    "data",
                                    Nodes.Obj(
                                        ("type", JsonValue.Create("string")),
                                        ("contentEncoding", JsonValue.Create("base64"))
                                    )
                                )
                            )
                        )
                    ),
                    Nodes.Obj(
                        ("type", JsonValue.Create("object")),
                        (
                            "required",
                            Nodes.Arr(
                                JsonValue.Create("$type"),
                                JsonValue.Create("contentLength"),
                                JsonValue.Create("contentType"),
                                JsonValue.Create("fileName")
                            )
                        ),
                        (
                            "properties",
                            Nodes.Obj(
                                ("$type", Nodes.Obj(("const", JsonValue.Create("head")))),
                                (
                                    "contentLength",
                                    Nodes.Obj(
                                        (
                                            "type",
                                            Nodes.Arr(
                                                JsonValue.Create("integer"),
                                                JsonValue.Create("null")
                                            )
                                        )
                                    )
                                ),
                                ("contentType", Nodes.Obj(("type", JsonValue.Create("string")))),
                                (
                                    "fileName",
                                    Nodes.Obj(
                                        (
                                            "type",
                                            Nodes.Arr(
                                                JsonValue.Create("string"),
                                                JsonValue.Create("null")
                                            )
                                        )
                                    )
                                )
                            )
                        )
                    )
                )
            )
        );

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

    // The bytes of a key and its value written as a JSON member: the two quotes of each, a colon and a comma.
    private static long KeyValue(string key, string value) => Utf8(key) + Utf8(value) + 6;

    private static long Utf8(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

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

    // The same pattern as RouteKey.Normalize: a parameter is a lower-case name in braces.
    [GeneratedRegex(@"\{[a-z][A-Za-z0-9]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterName();
}
