// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>A path parameter of an operation, in catalog order (OT-CAT-062).</summary>
internal sealed record ParameterDecl(string Name, string Type);

/// <summary>The file transfer contract of a <c>file-download</c> or <c>file-upload</c> operation (OT-CAT-065 to 069).</summary>
internal sealed record FileDecl(
    IReadOnlyList<string> MediaTypes,
    long MaxFileBytes,
    long MaxTotalBytes,
    int MinFiles,
    int MaxFiles,
    string Disposition
);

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
    string? Obsolete,
    FileDecl? File = null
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
        var roles = TryReadRoles(service, out var explicitRoles) ? explicitRoles : [];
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
        var roles = TryReadRoles(hub, out var explicitRoles) ? explicitRoles : serviceRoles;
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
        var effectiveRoles = TryReadRoles(operation, out var explicitRoles)
            ? explicitRoles
            : inheritedRoles;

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
            operation.Get("response")?.Text ?? string.Empty,
            [.. operation.Get("problems")!.Items.Select(p => (int)p.Integer)],
            effectiveRoles,
            operation.Get("summary")?.Text,
            operation.Get("description")?.Text,
            operation.Get("obsolete")?.Text,
            ReadFile(operation)
        );
    }

    private static FileDecl? ReadFile(JsonValue operation)
    {
        var file = operation.Get("file");
        if (file is null)
        {
            return null;
        }

        var isDownload = operation.Get("shape")!.Text == "file-download";
        var mediaTypes = file.Get("mediaTypes")!.Items.Select(m => m.Text).ToList();
        var maxFile = isDownload
            ? (long)file.Get("maxBytes")!.Integer
            : (long)file.Get("maxFileBytes")!.Integer;
        var maxTotal = isDownload ? maxFile : (long)file.Get("maxTotalBytes")!.Integer;
        var minFiles = !isDownload && file.Get("minFiles") is { } min ? (int)min.Integer : 1;
        var maxFiles = !isDownload && file.Get("maxFiles") is { } max ? (int)max.Integer : 1;
        var disposition =
            isDownload && file.Get("disposition") is { } disp ? disp.Text : "attachment";
        return new FileDecl(mediaTypes, maxFile, maxTotal, minFiles, maxFiles, disposition);
    }

    /// <summary>
    /// Reads <c>security.roles</c> when present: returns <see langword="false"/> when <c>security</c> is absent
    /// (inherit), or <see langword="true"/> with <paramref name="roles"/> equal to <see langword="null"/> for
    /// anonymous or the listed roles otherwise (OT-CAT-120, OT-CAT-121).
    /// </summary>
    private static bool TryReadRoles(JsonValue node, out IReadOnlyList<string>? roles)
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
