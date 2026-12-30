// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>A path parameter of an operation, in catalog order (OT-CAT-062).</summary>
internal sealed record ParameterDecl(string Name, string Type);

/// <summary>One operation of a service or hub after the catalog shape has been accepted.</summary>
internal sealed record OperationDecl(
    string Name,
    string Pattern,
    string ComposedPath,
    string Shape,
    string? Method,
    IReadOnlyList<string> Transports,
    IReadOnlyList<ParameterDecl> Parameters,
    string? Request,
    string Response,
    IReadOnlyList<int> Problems,
    IReadOnlyList<string>? Roles,
    string? Summary,
    string? Description,
    string? Obsolete
)
{
    /// <summary>True when the operation lists the session pair.</summary>
    public bool OnSession => Transports.Contains("websocket", System.StringComparer.Ordinal);
}

/// <summary>The record types of a record hub (OT-CAT-080).</summary>
internal sealed record RecordDecl(string Type, string Patch);

/// <summary>One hub of a service.</summary>
internal sealed record HubDecl(
    string Id,
    string Pattern,
    string ComposedPath,
    IReadOnlyList<string>? Roles,
    IReadOnlyList<OperationDecl> Operations,
    RecordDecl? Record,
    string? Description,
    string? Obsolete
)
{
    /// <summary>The protocol client-channel key of this hub (OT-SES-610).</summary>
    public string ClientChannelPath => ServiceModel.Join(ComposedPath, "client");
}

/// <summary>One service of a catalog.</summary>
internal sealed record ServiceDecl(
    string Id,
    string? Pattern,
    string? Mount,
    IReadOnlyList<string>? Roles,
    IReadOnlyList<HubDecl> Hubs,
    IReadOnlyList<OperationDecl> Operations,
    string? Description,
    string? Obsolete
);

/// <summary>Reads the services of a schema-valid catalog into the model the generator emits from.</summary>
internal static class ServiceModel
{
    /// <summary>The services of <paramref name="catalog"/>, in document order, with effective roles already joined.</summary>
    public static IReadOnlyList<ServiceDecl> Read(JsonValue catalog) =>
        [.. catalog.Get("services")!.Items.Select(ReadService)];

    /// <summary>Joins path segments, skipping absent or empty ones (catalog.md 8.1).</summary>
    public static string Join(params string?[] segments) =>
        string.Join('/', segments.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary><c>Pascal(id)</c> of catalog.md section 10.</summary>
    public static string Pascal(string id) =>
        string.Concat(id.Split('-').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static ServiceDecl ReadService(JsonValue service)
    {
        var id = service.Get("id")!.Text;
        var pattern = service.Get("pattern")?.Text;
        // Absent service.security is deny-all []; stated null is anonymous (format 1.1, OT-CAT-121).
        var roles = TryRolesOf(service, out var stated) ? stated : [];
        var hubs = service.Get("hubs")!.Items.Select(hub => ReadHub(hub, pattern, roles)).ToList();
        var operations = service
            .Get("operations")!
            .Items.Select(op => ReadOperation(op, pattern, null, roles))
            .ToList();
        return new ServiceDecl(
            id,
            pattern,
            service.Get("mount")?.Text,
            roles,
            hubs,
            operations,
            service.Get("description")?.Text,
            service.Get("obsolete")?.Text
        );
    }

    private static HubDecl ReadHub(
        JsonValue hub,
        string? servicePattern,
        IReadOnlyList<string>? serviceRoles
    )
    {
        var pattern = hub.Get("pattern")!.Text;
        var composed = Join(servicePattern, pattern);
        var roles = TryRolesOf(hub, out var stated) ? stated : serviceRoles;
        var operations = hub.Get("operations")!
            .Items.Select(op => ReadOperation(op, servicePattern, pattern, roles))
            .ToList();
        var record = hub.Get("record");
        return new HubDecl(
            hub.Get("id")!.Text,
            pattern,
            composed,
            roles,
            operations,
            record is null
                ? null
                : new RecordDecl(record.Get("type")!.Text, record.Get("patch")!.Text),
            hub.Get("description")?.Text,
            hub.Get("obsolete")?.Text
        );
    }

    private static OperationDecl ReadOperation(
        JsonValue operation,
        string? servicePattern,
        string? hubPattern,
        IReadOnlyList<string>? inheritedRoles
    )
    {
        var pattern = operation.Get("pattern")!.Text;
        IReadOnlyList<string>? effectiveRoles;
        if (operation.Get("security") is { } security)
        {
            var roles = security.Get("roles")!;
            effectiveRoles =
                roles.Kind == JsonValueKind.Null ? null : [.. roles.Items.Select(r => r.Text)];
        }
        else
        {
            effectiveRoles = inheritedRoles;
        }

        return new OperationDecl(
            operation.Get("name")!.Text,
            pattern,
            Join(servicePattern, hubPattern, pattern),
            operation.Get("shape")!.Text,
            operation.Get("method")?.Text,
            [.. operation.Get("transports")!.Items.Select(t => t.Text)],
            [
                .. operation
                    .Get("parameters")!
                    .Items.Select(p => new ParameterDecl(p.Get("name")!.Text, p.Get("type")!.Text)),
            ],
            operation.Get("request")?.Text,
            operation.Get("response")!.Text,
            [.. operation.Get("problems")!.Items.Select(p => (int)p.Integer)],
            effectiveRoles,
            operation.Get("summary")?.Text,
            operation.Get("description")?.Text,
            operation.Get("obsolete")?.Text
        );
    }

    /// <summary>
    /// True when <c>security</c> is present. <paramref name="roles"/> is then <see langword="null"/> for
    /// <c>{ "roles": null }</c> (anonymous) or the listed roles. False when <c>security</c> is absent (inherit).
    /// </summary>
    private static bool TryRolesOf(JsonValue node, out IReadOnlyList<string>? roles)
    {
        var security = node.Get("security");
        if (security is null)
        {
            roles = null;
            return false;
        }

        var value = security.Get("roles")!;
        roles = value.Kind == JsonValueKind.Null ? null : [.. value.Items.Select(r => r.Text)];
        return true;
    }
}
