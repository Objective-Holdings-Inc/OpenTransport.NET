// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenTransport.OpenApi;

internal sealed class Catalog
{
    public required string Title { get; init; }

    public required string Version { get; init; }

    public required IReadOnlyList<CatalogType> Types { get; init; }

    public required IReadOnlyList<CatalogService> Services { get; init; }

    public required IReadOnlyList<TypeExpr> ClosedUses { get; init; }

    public IReadOnlyDictionary<string, CatalogType> ByName { get; init; } =
        new Dictionary<string, CatalogType>(StringComparer.Ordinal);

    public static Catalog Parse(string json)
    {
        JsonNode node;
        try
        {
            node =
                JsonNode.Parse(
                    json,
                    documentOptions: new JsonDocumentOptions
                    {
                        AllowTrailingCommas = false,
                        CommentHandling = JsonCommentHandling.Disallow,
                        // a repeated key is read one way by one reader and another way by the next (the marker, the roles)
                        AllowDuplicateProperties = false,
                    }
                ) ?? throw new OpenApiException("invalid-catalog", "the catalog is empty");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a property name with a lone surrogate, which the duplicate-key check of the parser reads.
            throw new OpenApiException("invalid-catalog", "the catalog is not JSON: " + e.Message);
        }

        if (node is not JsonObject root)
        {
            throw new OpenApiException("invalid-catalog", "the catalog is not an object");
        }

        try
        {
            return Read(root);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            // A member of the wrong kind (a number where a string is, text with a lone surrogate) is a refused catalog,
            // not a defect of the emitter (#89).
            throw new OpenApiException(
                "invalid-catalog",
                "the catalog holds a value of the wrong kind: " + e.Message
            );
        }
    }

    private static Catalog Read(JsonObject root)
    {
        var format = root["format"]?.GetValue<string>();
        if (format != "1.0")
        {
            throw new OpenApiException(
                "unsupported-format",
                "unsupported-format: OpenAPI emission writes catalog format 1.0, not '"
                    + (format ?? "")
                    + "'"
            );
        }

        var info = root["info"] as JsonObject ?? [];
        var types = new List<CatalogType>();
        foreach (var entry in Array(root["types"]))
        {
            types.Add(ReadType(Entry(entry, "a type")));
        }

        var services = new List<CatalogService>();
        foreach (var entry in Array(root["services"]))
        {
            services.Add(ReadService(Entry(entry, "a service")));
        }

        var closed = new List<TypeExpr>();
        foreach (var entry in Array(root["closedUses"]))
        {
            var text =
                entry is JsonValue v && v.TryGetValue<string>(out var closedUse)
                    ? closedUse
                    : throw new OpenApiException("invalid-catalog", "a closed use is not a string");
            closed.Add(TypeExpressions.Parse(text));
        }

        var byName = new Dictionary<string, CatalogType>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (!byName.TryAdd(type.Name, type))
            {
                throw new OpenApiException(
                    "invalid-catalog",
                    "the catalog declares the type '" + type.Name + "' twice"
                );
            }
        }

        return new Catalog
        {
            Title = info["title"]?.GetValue<string>() ?? "",
            Version = info["version"]?.GetValue<string>() ?? "",
            Types = types,
            Services = services,
            ClosedUses = closed,
            ByName = byName,
        };
    }

    // A key this reader needs: missing, null or not a string is a refused catalog, never a NullReferenceException. The
    // emitter called directly has not been through the check that emit-openapi runs first (#157).
    private static string Required(JsonObject owner, string key) =>
        owner[key] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : throw new OpenApiException(
                "invalid-catalog",
                $"the catalog lacks '{key}', or it is not a string, in an entry that needs it"
            );

    // An entry of a list that is not an object is no entry to skip: a reader refuses every form but the one (OT-CAT-001).
    private static JsonObject Entry(JsonNode? node, string what) =>
        node as JsonObject
        ?? throw new OpenApiException("invalid-catalog", what + " is not an object");

    private static CatalogType ReadType(JsonObject o)
    {
        var entry = Required(o, "entry");
        var members = new List<CatalogMember>();
        var enumMembers = new List<CatalogEnumMember>();
        var cases = new List<CatalogCase>();
        if (entry is "object" or "union")
        {
            members = ReadMembers(o);
        }
        else if (entry == "enum")
        {
            foreach (var m in Array(o["members"]))
            {
                var member = Entry(m, "an enum member");
                if (member["value"] is null)
                {
                    throw new OpenApiException("invalid-catalog", "an enum member has no value");
                }

                enumMembers.Add(
                    new CatalogEnumMember(
                        Required(member, "name"),
                        member["value"]!.DeepClone(),
                        member["description"]?.GetValue<string>(),
                        member["obsolete"] is not null
                    )
                );
            }
        }

        if (entry == "union")
        {
            foreach (var c in Array(o["cases"]))
            {
                var kase = Entry(c, "a union case");

                cases.Add(
                    new CatalogCase(
                        Required(kase, "id"),
                        Required(kase, "type"),
                        kase["tag"]?.GetValue<int>() ?? cases.Count
                    )
                );
            }
        }

        var parameters = new List<string>();
        foreach (var p in Array(o["parameters"]))
        {
            if (p is JsonValue v)
            {
                parameters.Add(v.GetValue<string>());
            }
        }

        return new CatalogType
        {
            Name = Required(o, "name"),
            Entry = entry,
            Description = o["description"]?.GetValue<string>(),
            Abstract = o["abstract"]?.GetValue<bool>() ?? false,
            Parent = o["parent"] is JsonValue parent
                ? TypeExpressions.Parse(parent.GetValue<string>())
                : null,
            Underlying = o["underlying"]?.GetValue<string>(),
            Flags = o["flags"]?.GetValue<bool>() ?? false,
            Parameters = parameters,
            Members = members,
            EnumMembers = enumMembers,
            Cases = cases,
            Obsolete = o["obsolete"] is not null,
        };
    }

    private static CatalogService ReadService(JsonObject o)
    {
        IReadOnlyList<string> serviceRoles = TryReadSecurity(
            o,
            "service",
            allowNull: false,
            out var explicitServiceRoles
        )
            ? explicitServiceRoles!
            : [];
        var hubs = new List<CatalogHub>();
        foreach (var h in Array(o["hubs"]))
        {
            var hub = Entry(h, "a hub");
            var read = ReadHub(hub, serviceRoles);
            CheckAnonymous(read.Operations, IsRecordHub(hub));
            hubs.Add(read);
        }

        var operations = new List<CatalogOperation>();
        foreach (var op in Array(o["operations"]))
        {
            operations.Add(ReadOperation(Entry(op, "an operation"), serviceRoles));
        }

        CheckAnonymous(operations, recordHub: false);
        return new CatalogService
        {
            Id = Required(o, "id"),
            Pattern = o["pattern"]?.GetValue<string>(),
            Mount = o["mount"]?.GetValue<string>(),
            Roles = serviceRoles,
            Hubs = hubs,
            Operations = operations,
            Description = o["description"]?.GetValue<string>(),
        };
    }

    private static CatalogHub ReadHub(JsonObject o, IReadOnlyList<string> serviceRoles)
    {
        // The effective roles are the hub's own, even when empty, else the service's (catalog.md 8.2).
        IReadOnlyList<string> hubRoles = TryReadSecurity(
            o,
            "hub",
            allowNull: false,
            out var explicitHubRoles
        )
            ? explicitHubRoles!
            : serviceRoles;
        var operations = new List<CatalogOperation>();
        foreach (var op in Array(o["operations"]))
        {
            operations.Add(ReadOperation(Entry(op, "an operation"), hubRoles));
        }

        return new CatalogHub
        {
            Id = Required(o, "id"),
            Pattern = Required(o, "pattern"),
            Roles = hubRoles,
            Operations = operations,
            Description = o["description"]?.GetValue<string>(),
        };
    }

    private static CatalogOperation ReadOperation(
        JsonObject o,
        IReadOnlyList<string> inheritedRoles
    )
    {
        var parameters = new List<CatalogParameter>();
        foreach (var p in Array(o["parameters"]))
        {
            var param = Entry(p, "a parameter");

            parameters.Add(
                new CatalogParameter(
                    Required(param, "name"),
                    TypeExpressions.Parse(Required(param, "type")),
                    param["description"]?.GetValue<string>()
                )
            );
        }

        var problems = new List<int>();
        foreach (var p in Array(o["problems"]))
        {
            if (p is JsonValue v)
            {
                problems.Add(v.GetValue<int>());
            }
        }

        var transports = new List<string>();
        foreach (var t in Array(o["transports"]))
        {
            if (t is JsonValue v)
            {
                transports.Add(v.GetValue<string>());
            }
        }

        var request = o["request"]?.GetValue<string>();
        var roles = TryReadSecurity(o, "operation", allowNull: true, out var explicitRoles)
            ? explicitRoles
            : inheritedRoles;
        return new CatalogOperation
        {
            Name = Required(o, "name"),
            Pattern = o["pattern"]?.GetValue<string>() ?? "",
            Shape = Required(o, "shape"),
            Method = transports.Contains("rest") ? Required(o, "method") : null,
            Transports = transports,
            Parameters = parameters,
            Request = request is null ? null : TypeExpressions.Parse(request),
            Response = TypeExpressions.Parse(Required(o, "response")),
            Problems = problems,
            Summary = o["summary"]?.GetValue<string>(),
            Description = o["description"]?.GetValue<string>(),
            Obsolete = o["obsolete"] is not null,
            Roles = roles,
        };
    }

    /// <summary>
    /// OT-CAT-120: an anonymous operation (<c>security.roles: null</c>) is no push and no operation of a record hub.
    /// </summary>
    private static void CheckAnonymous(IReadOnlyList<CatalogOperation> operations, bool recordHub)
    {
        foreach (var operation in operations.Where(o => o.Roles is null))
        {
            if (operation.Shape == "push")
            {
                throw new OpenApiException(
                    "anonymous-on-push",
                    $"the push '{operation.Name}' is marked anonymous (OT-CAT-120)"
                );
            }

            if (recordHub)
            {
                throw new OpenApiException(
                    "anonymous-on-record",
                    $"'{operation.Name}' of a record hub is marked anonymous (OT-CAT-120)"
                );
            }
        }
    }

    private static List<CatalogMember> ReadMembers(JsonObject o)
    {
        var members = new List<CatalogMember>();
        foreach (var m in Array(o["members"]))
        {
            var member = Entry(m, "a member");
            members.Add(
                new CatalogMember(
                    Required(member, "name"),
                    TypeExpressions.Parse(Required(member, "type")),
                    member["position"]?.GetValue<int>() ?? members.Count,
                    member["description"]?.GetValue<string>(),
                    member["obsolete"]?.GetValue<string>(),
                    member["obsolete"] is not null
                )
            );
        }

        members.Sort((a, b) => a.Position.CompareTo(b.Position));
        return members;
    }

    /// <summary>
    /// Reads the unified <c>security</c> object of a service, hub, or operation (catalog.md 8.2, OT-CAT-120 to 122).
    /// Returns <see langword="false"/> when <c>security</c> is absent (inherit or default to <c>[]</c>); returns
    /// <see langword="true"/> when present, setting <paramref name="roles"/> to <see langword="null"/> only for
    /// <c>{ "roles": null }</c> when <paramref name="allowNull"/> is <see langword="true"/>. Anything else is refused.
    /// </summary>
    private static bool TryReadSecurity(
        JsonObject owner,
        string what,
        bool allowNull,
        out List<string>? roles
    )
    {
        if (!owner.TryGetPropertyValue("security", out var security))
        {
            roles = null;
            return false;
        }

        if (
            security is not JsonObject { Count: 1 } gate
            || !gate.TryGetPropertyValue("roles", out var rolesNode)
        )
        {
            throw Malformed(
                what,
                allowNull
                    ? "its security is not exactly { \"roles\": [...] } or { \"roles\": null }"
                    : "its security is not exactly { \"roles\": [...] }"
            );
        }

        if (rolesNode is null)
        {
            if (!allowNull)
            {
                throw Malformed(what, "its security.roles may not be null");
            }

            roles = null;
            return true;
        }

        if (rolesNode is not JsonArray array)
        {
            throw Malformed(what, "its security.roles is not an array");
        }

        var list = new List<string>(array.Count);
        foreach (var role in array)
        {
            if (role is not JsonValue v || !v.TryGetValue<string>(out var text))
            {
                throw Malformed(what, "the roles are not strings");
            }

            if (!IsRole(text))
            {
                throw new OpenApiException(
                    "invalid-name",
                    $"a {what} of the catalog is refused: role '{text}' is not ^[A-Za-z][A-Za-z0-9._-]*$ (OT-CAT-010)"
                );
            }

            if (list.Contains(text, StringComparer.Ordinal))
            {
                throw Malformed(what, "the roles are not unique");
            }

            list.Add(text);
        }

        for (var i = 1; i < list.Count; i++)
        {
            if (string.CompareOrdinal(list[i], list[i - 1]) < 0)
            {
                throw new OpenApiException(
                    "roles-order",
                    $"a {what} of the catalog is refused: the roles '{list[i - 1]}' and '{list[i]}' are not in ascending ordinal order (OT-CAT-122)"
                );
            }
        }

        roles = list;
        return true;
    }

    /// <summary>A hub with a <c>record</c> key is a record hub; the key holds exactly a <c>type</c> and a <c>patch</c> name.</summary>
    private static bool IsRecordHub(JsonObject hub)
    {
        if (!hub.TryGetPropertyValue("record", out var record))
        {
            return false;
        }

        if (
            record is not JsonObject { Count: 2 } keys
            || keys["type"] is not JsonValue type
            || !type.TryGetValue<string>(out var typeName)
            || !IsTypeName(typeName)
            || keys["patch"] is not JsonValue patch
            || !patch.TryGetValue<string>(out var patchName)
            || !IsTypeName(patchName)
        )
        {
            throw Malformed(
                "hub",
                "its record is not exactly { \"type\": a type name, \"patch\": a type name }"
            );
        }

        return true;
    }

    /// <summary>A role: ASCII, <c>^[A-Za-z][A-Za-z0-9._-]*$</c>.</summary>
    private static bool IsRole(string text) =>
        text.Length > 0
        && IsAsciiLetter(text[0])
        && text.All(c => IsAsciiLetter(c) || c is >= '0' and <= '9' or '.' or '_' or '-');

    /// <summary>A type name: ASCII, <c>^[A-Z][A-Za-z0-9]*$</c>.</summary>
    private static bool IsTypeName(string text) =>
        text.Length > 0
        && text[0] is >= 'A' and <= 'Z'
        && text.All(c => IsAsciiLetter(c) || c is >= '0' and <= '9');

    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static OpenApiException Malformed(string what, string why) =>
        new("schema", $"a {what} of the catalog is refused: {why} (OT-CAT-001, catalog.md 8.2)");

    private static JsonArray Array(JsonNode? node) => node as JsonArray ?? [];
}

internal sealed class CatalogType
{
    public required string Name { get; init; }

    public required string Entry { get; init; }

    public string? Description { get; init; }

    public bool Abstract { get; init; }

    public TypeExpr? Parent { get; init; }

    public string? Underlying { get; init; }

    public bool Flags { get; init; }

    public required IReadOnlyList<string> Parameters { get; init; }

    public required IReadOnlyList<CatalogMember> Members { get; init; }

    public required IReadOnlyList<CatalogEnumMember> EnumMembers { get; init; }

    public required IReadOnlyList<CatalogCase> Cases { get; init; }

    public bool Obsolete { get; init; }
}

internal sealed record CatalogMember(
    string Name,
    TypeExpr Type,
    int Position,
    string? Description,
    string? Obsolete,
    bool Deprecated
);

internal sealed record CatalogEnumMember(
    string Name,
    JsonNode Value,
    string? Description,
    bool Deprecated
);

internal sealed record CatalogCase(string Id, string Type, int Tag);

internal sealed class CatalogService
{
    public required string Id { get; init; }

    public string? Pattern { get; init; }

    public string? Mount { get; init; }

    public IReadOnlyList<string>? Roles { get; init; }

    public required IReadOnlyList<CatalogHub> Hubs { get; init; }

    public required IReadOnlyList<CatalogOperation> Operations { get; init; }

    public string? Description { get; init; }
}

internal sealed class CatalogHub
{
    public required string Id { get; init; }

    public required string Pattern { get; init; }

    public IReadOnlyList<string>? Roles { get; init; }

    public required IReadOnlyList<CatalogOperation> Operations { get; init; }

    public string? Description { get; init; }
}

internal sealed class CatalogOperation
{
    public required string Name { get; init; }

    public required string Pattern { get; init; }

    public required string Shape { get; init; }

    public string? Method { get; init; }

    public required IReadOnlyList<string> Transports { get; init; }

    public required IReadOnlyList<CatalogParameter> Parameters { get; init; }

    public TypeExpr? Request { get; init; }

    public required TypeExpr Response { get; init; }

    public required IReadOnlyList<int> Problems { get; init; }

    public string? Summary { get; init; }

    public string? Description { get; init; }

    public bool Obsolete { get; init; }

    /// <summary>The resolved effective <c>security.roles</c>: <see langword="null"/> is anonymous, empty is deny-all (OT-CAT-120).</summary>
    public IReadOnlyList<string>? Roles { get; init; }
}

internal sealed record CatalogParameter(string Name, TypeExpr Type, string? Description);

internal static class CatalogPaths
{
    public static string Join(params string?[] parts)
    {
        var filled = parts.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        return string.Join('/', filled);
    }
}
