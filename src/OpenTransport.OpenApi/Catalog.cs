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
                    }
                ) ?? throw new OpenApiException("invalid-catalog", "the catalog is empty");
        }
        catch (JsonException e)
        {
            throw new OpenApiException("invalid-catalog", "the catalog is not JSON: " + e.Message);
        }

        if (node is not JsonObject root)
        {
            throw new OpenApiException("invalid-catalog", "the catalog is not an object");
        }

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
            if (entry is not JsonObject o)
            {
                continue;
            }

            types.Add(ReadType(o));
        }

        var services = new List<CatalogService>();
        foreach (var entry in Array(root["services"]))
        {
            if (entry is JsonObject o)
            {
                services.Add(ReadService(o));
            }
        }

        var closed = new List<TypeExpr>();
        foreach (var entry in Array(root["closedUses"]))
        {
            var text = entry is JsonValue v ? v.GetValue<string>() : null;
            if (text is not null)
            {
                closed.Add(TypeExpressions.Parse(text));
            }
        }

        var byName = types.ToDictionary(t => t.Name, StringComparer.Ordinal);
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

    private static CatalogType ReadType(JsonObject o)
    {
        var entry = o["entry"]!.GetValue<string>();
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
                if (m is not JsonObject member || member["value"] is null)
                {
                    continue;
                }

                enumMembers.Add(
                    new CatalogEnumMember(
                        member["name"]!.GetValue<string>(),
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
                if (c is not JsonObject kase)
                {
                    continue;
                }

                cases.Add(
                    new CatalogCase(
                        kase["id"]!.GetValue<string>(),
                        kase["type"]!.GetValue<string>(),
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
            Name = o["name"]!.GetValue<string>(),
            Entry = o["entry"]!.GetValue<string>(),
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
        var hubs = new List<CatalogHub>();
        foreach (var h in Array(o["hubs"]))
        {
            if (h is JsonObject hub)
            {
                hubs.Add(ReadHub(hub));
            }
        }

        var operations = new List<CatalogOperation>();
        foreach (var op in Array(o["operations"]))
        {
            if (op is JsonObject body)
            {
                operations.Add(ReadOperation(body));
            }
        }

        return new CatalogService
        {
            Id = o["id"]!.GetValue<string>(),
            Pattern = o["pattern"]?.GetValue<string>(),
            Mount = o["mount"]?.GetValue<string>(),
            Roles = Roles(o["security"] as JsonObject),
            Hubs = hubs,
            Operations = operations,
            Description = o["description"]?.GetValue<string>(),
        };
    }

    private static CatalogHub ReadHub(JsonObject o)
    {
        var operations = new List<CatalogOperation>();
        foreach (var op in Array(o["operations"]))
        {
            if (op is JsonObject body)
            {
                operations.Add(ReadOperation(body));
            }
        }

        return new CatalogHub
        {
            Id = o["id"]!.GetValue<string>(),
            Pattern = o["pattern"]!.GetValue<string>(),
            Roles = Roles(o["security"] as JsonObject),
            Operations = operations,
            Description = o["description"]?.GetValue<string>(),
        };
    }

    private static CatalogOperation ReadOperation(JsonObject o)
    {
        var parameters = new List<CatalogParameter>();
        foreach (var p in Array(o["parameters"]))
        {
            if (p is not JsonObject param)
            {
                continue;
            }

            parameters.Add(
                new CatalogParameter(
                    param["name"]!.GetValue<string>(),
                    TypeExpressions.Parse(param["type"]!.GetValue<string>()),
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
        return new CatalogOperation
        {
            Name = o["name"]!.GetValue<string>(),
            Pattern = o["pattern"]?.GetValue<string>() ?? "",
            Shape = o["shape"]!.GetValue<string>(),
            Method = o["method"]!.GetValue<string>(),
            Transports = transports,
            Parameters = parameters,
            Request = request is null ? null : TypeExpressions.Parse(request),
            Response = TypeExpressions.Parse(o["response"]!.GetValue<string>()),
            Problems = problems,
            Summary = o["summary"]?.GetValue<string>(),
            Description = o["description"]?.GetValue<string>(),
            Obsolete = o["obsolete"] is not null,
        };
    }

    private static List<CatalogMember> ReadMembers(JsonObject o)
    {
        var members = new List<CatalogMember>();
        foreach (var m in Array(o["members"]))
        {
            if (m is not JsonObject member)
            {
                continue;
            }

            members.Add(
                new CatalogMember(
                    member["name"]!.GetValue<string>(),
                    TypeExpressions.Parse(member["type"]!.GetValue<string>()),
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

    private static IReadOnlyList<string>? Roles(JsonObject? security)
    {
        if (security is null || security["roles"] is not JsonArray roles)
        {
            return null;
        }

        return [.. roles.OfType<JsonValue>().Select(v => v.GetValue<string>())];
    }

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

    public required string Method { get; init; }

    public required IReadOnlyList<string> Transports { get; init; }

    public required IReadOnlyList<CatalogParameter> Parameters { get; init; }

    public TypeExpr? Request { get; init; }

    public required TypeExpr Response { get; init; }

    public required IReadOnlyList<int> Problems { get; init; }

    public string? Summary { get; init; }

    public string? Description { get; init; }

    public bool Obsolete { get; init; }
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
