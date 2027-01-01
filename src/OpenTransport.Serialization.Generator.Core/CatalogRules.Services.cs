using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// The service, hub, operation, security, record-hub and <c>[ClientDefault]</c> reachability rules of
/// <c>spec/catalog.md</c> (OT-CAT-010, 011, 060 to 064, 070, 071, 080, 091 to 095, 111, 120 to 122).
/// </summary>
internal sealed partial class CatalogRules
{
    private const int MAX_PATTERN_CODE_POINTS = 8192;

    private static readonly HashSet<string> ValidShapes = new(StringComparer.Ordinal)
    {
        "unary",
        "server-stream",
        "client-stream",
        "duplex",
        "push",
        "file-download",
        "file-upload",
    };

    private static readonly HashSet<string> ValidMethods = new(StringComparer.Ordinal)
    {
        "GET",
        "DELETE",
        "POST",
        "PATCH",
    };

    private static readonly HashSet<string> ValidTransports = new(StringComparer.Ordinal)
    {
        "rest",
        "websocket",
        "webtransport",
    };

    private static readonly HashSet<int> ValidProblemStatuses =
    [
        400,
        401,
        403,
        404,
        409,
        413,
        422,
        429,
        503,
    ];

    private static readonly HashSet<string> PathParameterKinds = new(StringComparer.Ordinal)
    {
        "boolean",
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
        "string",
        "uuid",
        "date",
        "time",
        "datetime",
    };

    private static readonly HashSet<string> ReservedParameterNames = new(StringComparer.Ordinal)
    {
        "request",
        "cancellationToken",
        "call",
        "session",
    };

    private void CheckServices()
    {
        if (_document.Services.Count == 0)
        {
            return;
        }

        var reservedRoutes = new HashSet<string>(StringComparer.Ordinal);
        var reservedLengths = new HashSet<int>();
        foreach (var service in _document.Services)
        {
            foreach (var hub in service.Hubs)
            {
                var reserved = CatalogPath.Fold(
                    CatalogPath.Join(service.Pattern, hub.Pattern, "client")
                );
                reservedRoutes.Add(reserved);
                reservedLengths.Add(reserved.Length);
            }
        }

        var serviceIds = new Dictionary<string, CatalogService>(StringComparer.Ordinal);
        var composedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var foldedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var hubRoots = new Dictionary<string, string>(StringComparer.Ordinal);
        var mounts = new List<(string Mount, ISymbol? Symbol)>();
        var mountRoutes = new Dictionary<string, string>(StringComparer.Ordinal);
        var generatedNames = new List<(string Name, ISymbol? Symbol)>();

        foreach (var service in _document.Services)
        {
            CheckServiceId(service, serviceIds, generatedNames);
            CheckServiceTexts(service);
            CheckPattern(
                service.Pattern,
                allowEmpty: false,
                isOptional: true,
                service.Symbol,
                "service '" + service.Id + "' pattern"
            );
            CheckMount(service, mounts, mountRoutes);
            CheckSecurity(
                service.Security,
                allowNull: true,
                isPush: false,
                isRecordHub: false,
                service.Symbol,
                "service '" + service.Id + "'"
            );

            var sessionOps = 0;
            var opNames = new HashSet<string>(StringComparer.Ordinal);
            var serviceClientName = CatalogPath.Pascal(service.Id) + "Client";
            foreach (var op in service.Operations)
            {
                if (
                    CheckOperation(
                        op,
                        service,
                        hub: null,
                        opNames,
                        serviceClientName,
                        composedPaths,
                        foldedPaths,
                        reservedRoutes,
                        reservedLengths
                    )
                )
                {
                    sessionOps++;
                }
            }

            var hubIds = new Dictionary<string, CatalogHub>(StringComparer.Ordinal);
            foreach (var hub in service.Hubs)
            {
                CheckHub(
                    hub,
                    service,
                    hubIds,
                    hubRoots,
                    composedPaths,
                    foldedPaths,
                    reservedRoutes,
                    reservedLengths,
                    generatedNames,
                    ref sessionOps
                );
            }

            if (sessionOps > 0 && string.IsNullOrEmpty(service.Mount))
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    service.Symbol,
                    "mount-required",
                    "service '"
                        + service.Id
                        + "' has session operations and must declare a mount (OT-CAT-061)"
                );
            }
        }

        CheckMountsAgainstPaths(mounts, composedPaths);
        CheckGeneratedClientNames(generatedNames);
    }

    private void CheckServiceId(
        CatalogService service,
        Dictionary<string, CatalogService> serviceIds,
        List<(string Name, ISymbol? Symbol)> generatedNames
    )
    {
        if (!IsId(service.Id))
        {
            Fault(
                OtsDiagnostics.CatalogName,
                service.Symbol,
                "invalid-name",
                "service id '"
                    + service.Id
                    + "' does not match ^[a-z][a-z0-9]*(-[a-z0-9]+)*$ (OT-CAT-010)"
            );
            return;
        }

        if (serviceIds.ContainsKey(service.Id))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                service.Symbol,
                "duplicate-service-id",
                "service id '" + service.Id + "' is declared more than once (OT-CAT-070)"
            );
            return;
        }

        serviceIds[service.Id] = service;
        var pascal = CatalogPath.Pascal(service.Id);
        generatedNames.Add((pascal + "Client", service.Symbol));
        generatedNames.Add((pascal + "Catalog", service.Symbol));
        generatedNames.Add((pascal + "Dispatcher", service.Symbol));
        generatedNames.Add((pascal + "Bindings", service.Symbol));
        generatedNames.Add((pascal + "Service", service.Symbol));
    }

    private void CheckServiceTexts(CatalogService service)
    {
        CheckOptionalFreeText(
            service.Symbol,
            "service '" + service.Id + "' description",
            service.Description,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );
        CheckOptionalFreeText(
            service.Symbol,
            "service '" + service.Id + "' obsolete",
            service.Obsolete,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );
    }

    private void CheckMount(
        CatalogService service,
        List<(string Mount, ISymbol? Symbol)> mounts,
        Dictionary<string, string> mountRoutes
    )
    {
        if (service.Mount is null)
        {
            return;
        }

        if (
            service.Mount.IndexOf("://", StringComparison.Ordinal) >= 0
            || !CatalogPath.IsMountPattern(service.Mount)
        )
        {
            Fault(
                OtsDiagnostics.CatalogService,
                service.Symbol,
                "invalid-pattern",
                "mount '"
                    + service.Mount
                    + "' of service '"
                    + service.Id
                    + "' is not a valid relative mount path (OT-CAT-070)"
            );
            return;
        }

        mounts.Add((service.Mount, service.Symbol));
        foreach (var route in new[] { service.Mount, service.Mount + "-ws" })
        {
            var folded = CatalogPath.Fold(route);
            if (mountRoutes.TryGetValue(folded, out var existing))
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    service.Symbol,
                    "duplicate-mount",
                    "mount route '"
                        + route
                        + "' of service '"
                        + service.Id
                        + "' collides with mount '"
                        + existing
                        + "' (OT-CAT-070)"
                );
            }
            else
            {
                mountRoutes[folded] = service.Mount;
            }
        }
    }

    private void CheckHub(
        CatalogHub hub,
        CatalogService service,
        Dictionary<string, CatalogHub> hubIds,
        Dictionary<string, string> hubRoots,
        Dictionary<string, string> composedPaths,
        Dictionary<string, string> foldedPaths,
        HashSet<string> reservedRoutes,
        HashSet<int> reservedLengths,
        List<(string Name, ISymbol? Symbol)> generatedNames,
        ref int sessionOps
    )
    {
        if (!IsId(hub.Id))
        {
            Fault(
                OtsDiagnostics.CatalogName,
                hub.Symbol,
                "invalid-name",
                "hub id '"
                    + hub.Id
                    + "' in service '"
                    + service.Id
                    + "' does not match ^[a-z][a-z0-9]*(-[a-z0-9]+)*$ (OT-CAT-010)"
            );
        }
        else if (hubIds.ContainsKey(hub.Id))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                hub.Symbol,
                "duplicate-hub-id",
                "hub id '"
                    + hub.Id
                    + "' is declared more than once in service '"
                    + service.Id
                    + "' (OT-CAT-070)"
            );
        }
        else
        {
            hubIds[hub.Id] = hub;
            var pascal = CatalogPath.Pascal(hub.Id);
            generatedNames.Add((pascal + "HubClient", hub.Symbol));
            generatedNames.Add((pascal + "Hub", hub.Symbol));
            if (hub.Record is not null)
            {
                generatedNames.Add((pascal + "RecordHub", hub.Symbol));
                generatedNames.Add((pascal + "RecordHandle", hub.Symbol));
            }
        }

        CheckOptionalFreeText(
            hub.Symbol,
            "hub '" + hub.Id + "' description",
            hub.Description,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );
        CheckOptionalFreeText(
            hub.Symbol,
            "hub '" + hub.Id + "' obsolete",
            hub.Obsolete,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );

        CheckPattern(
            hub.Pattern,
            allowEmpty: false,
            isOptional: false,
            hub.Symbol,
            "hub '" + hub.Id + "' pattern"
        );

        var hubRoot = CatalogPath.Join(service.Pattern, hub.Pattern);
        var foldedRoot = CatalogPath.Fold(hubRoot);
        if (IsReservedRoute(foldedRoot, reservedRoutes, reservedLengths))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                hub.Symbol,
                "reserved-pattern",
                "hub root '"
                    + hubRoot
                    + "' of hub '"
                    + hub.Id
                    + "' collides with a reserved '<hub>/client' channel route (OT-CAT-061)"
            );
        }
        else if (hubRoots.TryGetValue(foldedRoot, out var existingHub))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                hub.Symbol,
                "duplicate-path",
                "hub root '"
                    + hubRoot
                    + "' of hub '"
                    + hub.Id
                    + "' collides with hub '"
                    + existingHub
                    + "' (OT-CAT-070)"
            );
        }
        else
        {
            hubRoots[foldedRoot] = hub.Id;
        }

        var hubHasPush = hub.Operations.Any(o => o.Shape == "push");
        var hubIsRecord = hub.Record is not null;
        CheckSecurity(
            hub.Security,
            allowNull: true,
            isPush: hubHasPush,
            isRecordHub: hubIsRecord,
            hub.Symbol,
            "hub '" + hub.Id + "'"
        );
        if (hubHasPush && hub.Security is null && service.Security is null)
        {
            Fault(
                OtsDiagnostics.CatalogSecurity,
                hub.Symbol,
                "roles-missing",
                "hub '"
                    + hub.Id
                    + "' declares a push operation and states no roles on itself or its service (OT-CAT-121)"
            );
        }

        if (hub.Security is null && service.Security is { Roles: null })
        {
            if (hubHasPush)
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    hub.Symbol,
                    "anonymous-on-push",
                    "hub '"
                        + hub.Id
                        + "' declares a push operation and inherits anonymous roles from its service (OT-CAT-120)"
                );
            }

            if (hubIsRecord)
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    hub.Symbol,
                    "anonymous-on-record",
                    "hub '"
                        + hub.Id
                        + "' is a record hub and inherits anonymous roles from its service (OT-CAT-120)"
                );
            }
        }

        if (hub.Operations.Count == 0)
        {
            Fault(
                OtsDiagnostics.CatalogService,
                hub.Symbol,
                "schema",
                "hub '" + hub.Id + "' has no operations; a hub requires at least one operation"
            );
        }

        var opNames = new HashSet<string>(StringComparer.Ordinal);
        var hubClientName = CatalogPath.Pascal(hub.Id) + "HubClient";
        var hasPush = hub.Operations.Any(o => o.Shape == "push");
        foreach (var op in hub.Operations)
        {
            if (
                CheckOperation(
                    op,
                    service,
                    hub,
                    opNames,
                    hubClientName,
                    composedPaths,
                    foldedPaths,
                    reservedRoutes,
                    reservedLengths
                )
            )
            {
                sessionOps++;
            }

            if (hasPush && op.Shape != "push" && op.Name == "OpenClientChannel")
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    op.Symbol,
                    "generated-name-collision",
                    "operation 'OpenClientChannel' in hub '"
                        + hub.Id
                        + "' clashes with the generated client channel method (OT-CAT-095)"
                );
            }
        }

        if (hub.Record is not null)
        {
            CheckRecordHub(hub, hub.Record);
        }
    }

    private bool CheckOperation(
        CatalogOperation op,
        CatalogService service,
        CatalogHub? hub,
        HashSet<string> opNames,
        string clientName,
        Dictionary<string, string> composedPaths,
        Dictionary<string, string> foldedPaths,
        HashSet<string> reservedRoutes,
        HashSet<int> reservedLengths
    )
    {
        var scopeLabel = hub is null ? "service '" + service.Id + "'" : "hub '" + hub.Id + "'";
        var opLabel = scopeLabel + " operation '" + op.Name + "'";

        if (!IsTypeName(op.Name))
        {
            Fault(
                OtsDiagnostics.CatalogName,
                op.Symbol,
                "invalid-name",
                "operation name '" + op.Name + "' does not match ^[A-Z][A-Za-z0-9]*$ (OT-CAT-010)"
            );
        }
        else
        {
            if (!opNames.Add(op.Name))
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    op.Symbol,
                    "duplicate-operation-name",
                    "operation name '"
                        + op.Name
                        + "' is declared more than once in "
                        + scopeLabel
                        + " (OT-CAT-070)"
                );
            }

            var lowered = Lowered(op.Name);
            if (CatalogNames.ReservedMemberNames.Contains(lowered))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    op.Symbol,
                    "reserved-member-name",
                    opLabel
                        + " clashes with a member defined on every C# or Dart object (OT-CAT-092)"
                );
            }
            else if (op.Name == clientName)
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    op.Symbol,
                    "member-named-as-its-type",
                    opLabel
                        + " has the same name as its generated client '"
                        + clientName
                        + "' (OT-CAT-092)"
                );
            }
            else if (op.Shape != "push" && op.Name == "Session")
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    op.Symbol,
                    "generated-name-collision",
                    opLabel + " clashes with the generated Dart 'session' field (OT-CAT-095)"
                );
            }
        }

        CheckOptionalFreeText(
            op.Symbol,
            opLabel + " summary",
            op.Summary,
            CatalogText.MAX_TITLE_LENGTH,
            singleLine: true
        );
        CheckOptionalFreeText(
            op.Symbol,
            opLabel + " description",
            op.Description,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );
        CheckOptionalFreeText(
            op.Symbol,
            opLabel + " obsolete",
            op.Obsolete,
            CatalogText.MAX_DESCRIPTION_LENGTH,
            singleLine: false
        );

        CheckPattern(
            op.Pattern,
            allowEmpty: true,
            isOptional: false,
            op.Symbol,
            opLabel + " pattern"
        );

        var normalized = CatalogPath.Normalize(op.ComposedPath);
        var folded = CatalogPath.Fold(op.ComposedPath);
        if (IsReservedRoute(folded, reservedRoutes, reservedLengths))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                op.Symbol,
                "reserved-pattern",
                "composed path '"
                    + op.ComposedPath
                    + "' of "
                    + opLabel
                    + " is reserved for a hub client channel (OT-CAT-061)"
            );
        }
        else if (composedPaths.TryGetValue(normalized, out var existing))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                op.Symbol,
                "duplicate-path",
                "composed path '"
                    + op.ComposedPath
                    + "' of "
                    + opLabel
                    + " collides with "
                    + existing
                    + " (OT-CAT-070)"
            );
        }
        else if (foldedPaths.TryGetValue(folded, out var caseExisting))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                op.Symbol,
                "path-case-collision",
                "composed path '"
                    + op.ComposedPath
                    + "' of "
                    + opLabel
                    + " differs only in ASCII case from "
                    + caseExisting
                    + " (OT-CAT-070)"
            );
        }
        else
        {
            composedPaths[normalized] = opLabel;
            foldedPaths[folded] = opLabel;
        }

        if (!ValidShapes.Contains(op.Shape))
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " has unknown shape '" + op.Shape + "'"
            );
        }

        var hasRest = op.Transports.Contains("rest", StringComparer.Ordinal);
        var hasWs = op.Transports.Contains("websocket", StringComparer.Ordinal);
        var hasWt = op.Transports.Contains("webtransport", StringComparer.Ordinal);
        var hasSession = hasWs && hasWt;

        if (
            op.Transports.Count == 0
            || op.Transports.Any(t => !ValidTransports.Contains(t))
            || op.Transports.Distinct(StringComparer.Ordinal).Count() != op.Transports.Count
            || hasWs != hasWt
        )
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "invalid-transports",
                opLabel
                    + " has invalid transports; websocket and webtransport must appear together and at least one transport is required (OT-CAT-061)"
            );
        }
        else
        {
            if (op.Shape is "duplex" or "push")
            {
                if (hasRest || !hasSession)
                {
                    Fault(
                        OtsDiagnostics.CatalogOperation,
                        op.Symbol,
                        "invalid-transports",
                        opLabel
                            + " of shape '"
                            + op.Shape
                            + "' must list the session pair only and must not list rest (OT-CAT-061)"
                    );
                }
            }
            else if (hub is null && !hasRest)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "invalid-transports",
                    opLabel + " outside a hub must list rest (OT-CAT-061)"
                );
            }

            if (hub is not null && !hasSession)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "invalid-transports",
                    opLabel + " in a hub must list the session pair (OT-CAT-061)"
                );
            }
        }

        if (op.Shape == "push" && hub is null)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "push-outside-hub",
                opLabel + " is a push and must be declared in a hub (OT-CAT-061)"
            );
        }

        // OT-CAT-060: method and request rules
        if (hasRest && op.Method is null)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "invalid-method",
                opLabel + " lists rest and must specify an HTTP method (OT-CAT-060)"
            );
        }
        else if (!hasRest && op.Method is not null)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "invalid-method",
                opLabel + " does not list rest and must not specify an HTTP method (OT-CAT-060)"
            );
        }
        else if (op.Method is not null && !ValidMethods.Contains(op.Method))
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "invalid-method",
                opLabel
                    + " has unsupported HTTP method '"
                    + op.Method
                    + "'; only GET, DELETE, POST and PATCH are allowed (OT-CAT-060)"
            );
        }

        if (op.Shape == "push")
        {
            if (op.Request is not null)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "request-not-allowed",
                    opLabel + " is a push and must not have a request (OT-CAT-060)"
                );
            }
        }
        else if (op.Shape == "unary")
        {
            if (hasRest && op.Method is "GET" or "DELETE" && op.Request is not null)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "request-not-allowed",
                    opLabel
                        + " uses "
                        + op.Method
                        + " over REST and must not have a request body (OT-CAT-060)"
                );
            }
            else if (hasRest && op.Method is "POST" or "PATCH" && op.Request is null)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "request-required",
                    opLabel
                        + " uses "
                        + op.Method
                        + " over REST and requires a request body (OT-CAT-060)"
                );
            }
        }
        else if (op.Shape is "server-stream" or "client-stream" or "duplex")
        {
            if (op.Request is null)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "request-required",
                    opLabel + " is streaming and requires a request frame type (OT-CAT-060)"
                );
            }

            if (hasRest && op.Method is "GET" or "DELETE")
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "invalid-method",
                    opLabel
                        + " is a REST stream and must use POST or PATCH, not "
                        + op.Method
                        + " (OT-CAT-060)"
                );
            }
        }

        // OT-CAT-062: path parameters
        CheckOperationParameters(op, opLabel);

        // OT-CAT-063: problems
        var seenProblems = new HashSet<int>();
        foreach (var status in op.Problems)
        {
            if (!ValidProblemStatuses.Contains(status))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "schema",
                    opLabel
                        + " declares unsupported problem status "
                        + status.ToString(CultureInfo.InvariantCulture)
                        + "; allowed statuses are 400, 401, 403, 404, 409, 413, 422, 429, 503 (405 and 500 are implied) (OT-CAT-063)"
                );
            }
            else if (!seenProblems.Add(status))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "schema",
                    opLabel
                        + " declares duplicate problem status "
                        + status.ToString(CultureInfo.InvariantCulture)
                        + " (OT-CAT-063)"
                );
            }
        }

        // OT-CAT-064: request and response types
        if (op.Request is not null)
        {
            CheckOperationType(op.Request, op.Symbol, opLabel + " request");
        }

        if (op.Response is not null)
        {
            CheckOperationType(op.Response, op.Symbol, opLabel + " response");
        }

        // OT-CAT-067 and OT-CAT-068: file transfer contract
        if (op.Shape is "file-download" or "file-upload")
        {
            CheckOperationFile(op, opLabel);
        }

        // OT-CAT-120 to 122: security
        if (op.Security is null && hub?.Security is null && service.Security is null)
        {
            Fault(
                OtsDiagnostics.CatalogSecurity,
                op.Symbol,
                "roles-missing",
                opLabel + " states no roles on itself, its hub or its service (OT-CAT-121)"
            );
        }

        CheckSecurity(
            op.Security,
            allowNull: true,
            isPush: op.Shape == "push",
            isRecordHub: hub?.Record is not null,
            op.Symbol,
            opLabel
        );

        return hasSession;
    }

    private static readonly HashSet<string> ActiveDownloadMediaTypes = new(StringComparer.Ordinal)
    {
        "application/ecmascript",
        "application/javascript",
        "application/x-ecmascript",
        "application/x-javascript",
        "application/xhtml+xml",
        "application/xml",
        "image/svg+xml",
        "multipart/x-mixed-replace",
        "text/ecmascript",
        "text/html",
        "text/javascript",
        "text/javascript1.0",
        "text/javascript1.1",
        "text/javascript1.2",
        "text/javascript1.3",
        "text/javascript1.4",
        "text/javascript1.5",
        "text/jscript",
        "text/livescript",
        "text/x-ecmascript",
        "text/x-javascript",
        "text/xml",
        "text/xsl",
    };

    private void CheckOperationFile(CatalogOperation op, string opLabel)
    {
        if (op.File is not { } file)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " is a file operation and requires a file contract (OT-CAT-065/066)"
            );
            return;
        }

        if (file.MediaTypes.Count == 0)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " must declare at least one media type (OT-CAT-067)"
            );
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mediaType in file.MediaTypes)
        {
            if (mediaType is null || !IsValidMediaType(mediaType))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "schema",
                    opLabel
                        + " declares invalid media type '"
                        + (mediaType ?? string.Empty)
                        + "' (OT-CAT-067)"
                );
                continue;
            }

            if (!seen.Add(mediaType))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "schema",
                    opLabel + " duplicates media type '" + mediaType + "' (OT-CAT-067)"
                );
            }

            if (op.Shape == "file-download" && IsActiveMediaType(mediaType))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "active-media-type",
                    opLabel
                        + " declares active media type '"
                        + mediaType
                        + "', which is forbidden on file-download (OT-CAT-067)"
                );
            }
        }

        if (op.Shape == "file-download")
        {
            if (file.MaxFileBytes <= 0)
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "schema",
                    opLabel + " file-download requires MaxBytes greater than 0 (OT-CAT-068)"
                );
            }

            return;
        }

        if (file.MaxFileBytes <= 0)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " file-upload requires MaxFileBytes greater than 0 (OT-CAT-068)"
            );
        }

        if (file.MaxTotalBytes <= 0)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " file-upload requires MaxTotalBytes greater than 0 (OT-CAT-068)"
            );
        }
        else if (file.MaxFileBytes > 0 && file.MaxTotalBytes < file.MaxFileBytes)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "file-limit-range",
                opLabel + " maxTotalBytes must not be below maxFileBytes (OT-CAT-068)"
            );
        }

        if (file.MinFiles < 1)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " file-upload requires MinFiles of at least 1 (OT-CAT-068)"
            );
        }

        if (file.MaxFiles < 1)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "schema",
                opLabel + " file-upload requires MaxFiles of at least 1 (OT-CAT-068)"
            );
        }
        else if (file.MinFiles >= 1 && file.MaxFiles < file.MinFiles)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "file-count-range",
                opLabel + " maxFiles must not be below minFiles (OT-CAT-068)"
            );
        }
    }

    private static bool IsActiveMediaType(string mediaType) =>
        ActiveDownloadMediaTypes.Contains(mediaType)
        || mediaType.EndsWith("+xml", StringComparison.Ordinal);

    // Spec mediaType pattern (OT-CAT-067):
    // ^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126}$ (maxLength 255).
    private static bool IsValidMediaType(string mediaType)
    {
        if (mediaType.Length is < 3 or > 255)
        {
            return false;
        }

        var slash = mediaType.IndexOf('/');
        if (slash <= 0 || slash == mediaType.Length - 1 || slash > 127)
        {
            return false;
        }

        if (mediaType.IndexOf('/', slash + 1) >= 0)
        {
            return false;
        }

        var subtypeLen = mediaType.Length - slash - 1;
        if (subtypeLen > 127)
        {
            return false;
        }

        return IsMediaTypePart(mediaType, 0, slash)
            && IsMediaTypePart(mediaType, slash + 1, subtypeLen);
    }

    private static bool IsMediaTypePart(string value, int start, int length)
    {
        if (!IsLowerAlphaDigit(value[start]))
        {
            return false;
        }

        for (var i = 1; i < length; i++)
        {
            var c = value[start + i];
            if (
                !IsLowerAlphaDigit(c)
                && c is not ('!' or '#' or '$' or '&' or '^' or '_' or '.' or '+' or '-')
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerAlphaDigit(char c) =>
        c is (>= 'a' and <= 'z') or (>= '0' and <= '9');

    private void CheckOperationParameters(CatalogOperation op, string opLabel)
    {
        var pathNames = CatalogPath.ParameterNames(op.ComposedPath);
        var seenPath = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in pathNames)
        {
            if (!seenPath.Add(name))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    op.Symbol,
                    "duplicate-path-parameter",
                    opLabel
                        + " repeats path parameter '{"
                        + name
                        + "}' in composed path '"
                        + op.ComposedPath
                        + "' (OT-CAT-062)"
                );
            }
        }

        var matches = pathNames.Count == op.Parameters.Count;
        for (var i = 0; matches && i < pathNames.Count; i++)
        {
            if (pathNames[i] != op.Parameters[i].Name)
            {
                matches = false;
            }
        }

        if (!matches)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                op.Symbol,
                "path-parameter-mismatch",
                opLabel
                    + " path parameters ["
                    + string.Join(", ", op.Parameters.Select(p => p.Name))
                    + "] do not match composed path '"
                    + op.ComposedPath
                    + "' braces ["
                    + string.Join(", ", pathNames)
                    + "] in order (OT-CAT-062)"
            );
        }

        foreach (var param in op.Parameters)
        {
            var at = param.Symbol ?? op.Symbol;
            if (!IsPathParameterName(param.Name))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "invalid-name",
                    "path parameter '"
                        + param.Name
                        + "' of "
                        + opLabel
                        + " does not match ^[a-z][A-Za-z0-9]*$ (OT-CAT-010)"
                );
            }
            else if (
                ReservedParameterNames.Contains(param.Name)
                // A file-upload method has file and files parameters of its own (the client refuses the same names).
                || (op.Shape == "file-upload" && param.Name is "file" or "files")
            )
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    at,
                    "reserved-parameter-name",
                    "path parameter '"
                        + param.Name
                        + "' of "
                        + opLabel
                        + " clashes with a generated method parameter (OT-CAT-095)"
                );
            }

            CheckOptionalFreeText(
                at,
                opLabel + " parameter '" + param.Name + "' description",
                param.Description,
                CatalogText.MAX_DESCRIPTION_LENGTH,
                singleLine: false
            );

            CheckExpression(param.Type, at, opLabel + " parameter '" + param.Name + "'", []);
            if (!IsValidPathParameterType(param.Type))
            {
                Fault(
                    OtsDiagnostics.CatalogOperation,
                    at,
                    "invalid-parameter-type",
                    "path parameter '"
                        + param.Name
                        + "' of "
                        + opLabel
                        + " has type '"
                        + param.Type.Text
                        + "', which has no canonical URL path form; use an integer kind, boolean, string, uuid, date, time, datetime or an enum (OT-CAT-062)"
                );
            }
        }
    }

    private bool IsValidPathParameterType(TypeExpr type) =>
        type switch
        {
            KindExpr k => PathParameterKinds.Contains(k.Kind),
            NamedExpr { Arguments.Count: 0 } n => _enums.Contains(n.Name),
            _ => false,
        };

    private void CheckOperationType(TypeExpr expr, ISymbol? at, string label)
    {
        CheckExpression(expr, at, label, []);
        if (expr is NullableExpr)
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                at,
                "nullable-operation-type",
                label + " must not be nullable (OT-CAT-064)"
            );
            return;
        }

        if (
            expr is NamedExpr named
            && _objects.TryGetValue(named.Name, out var obj)
            && obj.IsAbstract
        )
        {
            Fault(
                OtsDiagnostics.CatalogOperation,
                at,
                "abstract-type-used",
                label + " names abstract object type '" + named.Name + "' (OT-CAT-064)"
            );
        }
    }

    private void CheckSecurity(
        CatalogSecurity? security,
        bool allowNull,
        bool isPush,
        bool isRecordHub,
        ISymbol? at,
        string label
    )
    {
        if (security is null)
        {
            return;
        }

        if (security.Roles is null)
        {
            if (!allowNull)
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    at,
                    "schema",
                    label
                        + " sets security.roles to null, which is only allowed on an operation (OT-CAT-120)"
                );
                return;
            }

            if (isPush)
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    at,
                    "anonymous-on-push",
                    label + " is a push operation and cannot be anonymous (OT-CAT-120)"
                );
                return;
            }

            if (isRecordHub)
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    at,
                    "anonymous-on-record",
                    label + " belongs to a record hub and cannot be anonymous (OT-CAT-120)"
                );
            }

            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in security.Roles)
        {
            if (role is null || !IsRoleName(role))
            {
                Fault(
                    OtsDiagnostics.CatalogName,
                    at,
                    "invalid-name",
                    "role '"
                        + (role ?? "<null>")
                        + "' on "
                        + label
                        + " does not match ^[A-Za-z][A-Za-z0-9._-]*$ (OT-CAT-010)"
                );
            }
            else if (!seen.Add(role))
            {
                Fault(
                    OtsDiagnostics.CatalogSecurity,
                    at,
                    "schema",
                    "role '" + role + "' is repeated on " + label + " (OT-CAT-122)"
                );
            }
        }
    }

    private void CheckRecordHub(CatalogHub hub, CatalogRecordHub record)
    {
        var at = record.Symbol ?? hub.Symbol;
        var recordName = record.RecordType is NamedExpr { Arguments.Count: 0 } rn ? rn.Name : null;
        var patchName = record.PatchType is NamedExpr { Arguments.Count: 0 } pn ? pn.Name : null;

        if (
            recordName is null
            || !_objects.TryGetValue(recordName, out var recordObj)
            || recordObj.IsAbstract
            || recordObj.Parameters.Count > 0
        )
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                at,
                "invalid-record-type",
                "record type '"
                    + record.RecordType.Text
                    + "' of hub '"
                    + hub.Id
                    + "' must be a concrete, non-generic object type (OT-CAT-080)"
            );
        }
        else if (LacksRootUuidId(recordObj))
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                at,
                "invalid-record-type",
                "root ancestor of record type '"
                    + recordObj.Name
                    + "' in hub '"
                    + hub.Id
                    + "' declares no member 'id' of type uuid (OT-CAT-080)"
            );
        }

        if (
            patchName is null
            || !_objects.TryGetValue(patchName, out var patchObj)
            || patchObj.IsAbstract
            || patchObj.Parameters.Count > 0
        )
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                at,
                "invalid-record-type",
                "patch type '"
                    + record.PatchType.Text
                    + "' of hub '"
                    + hub.Id
                    + "' must be a concrete, non-generic object type (OT-CAT-080)"
            );
        }

        if (recordName is not null && patchName is not null && recordName == patchName)
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                at,
                "invalid-record-type",
                "patch type '"
                    + patchName
                    + "' of hub '"
                    + hub.Id
                    + "' must differ from record type '"
                    + recordName
                    + "' (OT-CAT-080)"
            );
        }

        var open = hub.Operations.FirstOrDefault(o => o.Name == "Open" && o.Shape == "duplex");
        if (open is null)
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                at,
                "record-operation-missing",
                "record hub '"
                    + hub.Id
                    + "' must declare a duplex operation named 'Open' (OT-CAT-080)"
            );
            return;
        }

        var openAt = open.Symbol ?? at;
        if (
            open.Parameters.Count != 1
            || open.Parameters[0].Name != "id"
            || open.Parameters[0].Type.Text != "uuid"
        )
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                openAt,
                "invalid-record-operation",
                "Open operation of record hub '"
                    + hub.Id
                    + "' must take exactly one path parameter 'id' of type uuid (OT-CAT-080)"
            );
        }

        if (patchName is not null && !MatchesTypeOrUnionCase(open.Request, patchName))
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                openAt,
                "invalid-record-operation",
                "Open operation request '"
                    + (open.Request?.Text ?? "<none>")
                    + "' of record hub '"
                    + hub.Id
                    + "' must be '"
                    + patchName
                    + "' or a union with a case of '"
                    + patchName
                    + "' (OT-CAT-080)"
            );
        }

        if (recordName is not null && !MatchesTypeOrUnionCase(open.Response, recordName))
        {
            Fault(
                OtsDiagnostics.CatalogRecordHub,
                openAt,
                "invalid-record-operation",
                "Open operation response '"
                    + (open.Response?.Text ?? "<none>")
                    + "' of record hub '"
                    + hub.Id
                    + "' must be '"
                    + recordName
                    + "' or a union with a case of '"
                    + recordName
                    + "' (OT-CAT-080)"
            );
        }
    }

    private bool LacksRootUuidId(CatalogObject obj)
    {
        CatalogType current = obj;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (current is CatalogObject { Parent: { } parent } && seen.Add(current.Name))
        {
            if (_objects.TryGetValue(parent.Name, out var parentObj))
            {
                current = parentObj;
            }
            else if (_unions.TryGetValue(parent.Name, out var parentUnion))
            {
                current = parentUnion;
                break;
            }
            else
            {
                break;
            }
        }

        return !OwnMembers(current).Any(m => m.Name == "id" && m.Type.Text == "uuid");
    }

    private bool MatchesTypeOrUnionCase(TypeExpr? expr, string targetName)
    {
        if (expr is not NamedExpr { Arguments.Count: 0 } named)
        {
            return false;
        }

        if (named.Name == targetName)
        {
            return true;
        }

        return _unions.TryGetValue(named.Name, out var union)
            && union.Cases.Any(c => c.Type == targetName);
    }

    private void CheckMountsAgainstPaths(
        List<(string Mount, ISymbol? Symbol)> mounts,
        Dictionary<string, string> composedPaths
    )
    {
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in composedPaths)
        {
            var key = CatalogPath.Fold(pair.Key);
            if (!folded.ContainsKey(key))
            {
                folded[key] = pair.Value;
            }
        }

        foreach (var (mount, symbol) in mounts)
        {
            foreach (var route in new[] { mount, mount + "-ws" })
            {
                if (folded.TryGetValue(CatalogPath.Fold(route), out var owner))
                {
                    Fault(
                        OtsDiagnostics.CatalogService,
                        symbol,
                        "duplicate-mount",
                        "mount route '" + route + "' collides with " + owner + " (OT-CAT-070)"
                    );
                }
            }
        }
    }

    private void CheckGeneratedClientNames(List<(string Name, ISymbol? Symbol)> generatedNames)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in _document.Types)
        {
            var key = type.SimpleName.ToUpperInvariant();
            if (!seen.ContainsKey(key))
            {
                seen[key] = "the type '" + type.Name + "'";
            }
        }

        foreach (var (name, symbol) in generatedNames)
        {
            var key = name.ToUpperInvariant();
            if (seen.TryGetValue(key, out var existing))
            {
                Fault(
                    OtsDiagnostics.CatalogService,
                    symbol,
                    "generated-name-collision",
                    "generated name '"
                        + name
                        + "' collides (case-insensitively) with "
                        + existing
                        + " (OT-CAT-091)"
                );
            }
            else
            {
                seen[key] = "the generated name '" + name + "'";
            }
        }
    }

    private void CheckPattern(
        string? pattern,
        bool allowEmpty,
        bool isOptional,
        ISymbol? at,
        string label
    )
    {
        if (pattern is null)
        {
            if (!isOptional)
            {
                Fault(OtsDiagnostics.CatalogService, at, "invalid-pattern", label + " is missing");
            }

            return;
        }

        if (CatalogPath.CodePointCount(pattern) > MAX_PATTERN_CODE_POINTS)
        {
            Fault(
                OtsDiagnostics.CatalogService,
                at,
                "schema",
                label
                    + " exceeds "
                    + MAX_PATTERN_CODE_POINTS.ToString(CultureInfo.InvariantCulture)
                    + " code points (OT-CAT-071)"
            );
            return;
        }

        if (!CatalogPath.IsPathPattern(pattern, allowEmpty))
        {
            Fault(
                OtsDiagnostics.CatalogService,
                at,
                "invalid-pattern",
                label + " '" + pattern + "' is not a valid path pattern (OT-CAT-070)"
            );
        }
    }

    private void CheckOptionalFreeText(
        ISymbol? at,
        string label,
        string? text,
        int maxLength,
        bool singleLine
    )
    {
        if (text is null)
        {
            return;
        }

        var fault =
            text.Length == 0
                ? "is empty: text must be a non-empty string"
                : CatalogText.Fault(text, maxLength, singleLine);
        if (fault is not null)
        {
            Fault(OtsDiagnostics.InvalidText, at, "invalid-text", label + " " + fault);
        }
    }

    /// <summary>OT-CAT-111: when services are present, every <c>[ClientDefault]</c> must be reachable from a request and not from a read.</summary>
    private void CheckClientDefaultReachability()
    {
        if (_document.Services.Count == 0)
        {
            return;
        }

        var hasAnyDefault = _document.Types.Any(t =>
            OwnMembers(t).Any(m => m.ClientDefaultJson is not null)
        );
        if (!hasAnyDefault)
        {
            return;
        }

        var requestSet = new HashSet<string>(StringComparer.Ordinal);
        var requestVisitedValue = new HashSet<string>(StringComparer.Ordinal);
        var requestVisitedParent = new HashSet<string>(StringComparer.Ordinal);

        var readSet = new HashSet<string>(StringComparer.Ordinal);
        var readVisitedValue = new HashSet<string>(StringComparer.Ordinal);
        var readVisitedParent = new HashSet<string>(StringComparer.Ordinal);

        foreach (var service in _document.Services)
        {
            foreach (var op in service.Operations)
            {
                WalkOperationReachability(
                    op,
                    requestSet,
                    requestVisitedValue,
                    requestVisitedParent,
                    readSet,
                    readVisitedValue,
                    readVisitedParent
                );
            }

            foreach (var hub in service.Hubs)
            {
                if (hub.Record is { } record)
                {
                    ValueWalkReachability(
                        record.PatchType,
                        requestSet,
                        requestVisitedValue,
                        requestVisitedParent
                    );
                    ValueWalkReachability(
                        record.RecordType,
                        readSet,
                        readVisitedValue,
                        readVisitedParent
                    );
                }

                foreach (var op in hub.Operations)
                {
                    WalkOperationReachability(
                        op,
                        requestSet,
                        requestVisitedValue,
                        requestVisitedParent,
                        readSet,
                        readVisitedValue,
                        readVisitedParent
                    );
                }
            }
        }

        foreach (var use in _document.ClosedUses)
        {
            ValueWalkReachability(use, readSet, readVisitedValue, readVisitedParent);
        }

        foreach (var type in _document.Types)
        {
            foreach (var member in OwnMembers(type))
            {
                if (member.ClientDefaultJson is null)
                {
                    continue;
                }

                var label = type.Name + "." + member.Symbol.Name;
                if (readSet.Contains(type.Name))
                {
                    Fault(
                        OtsDiagnostics.ClientDefault,
                        member.Symbol,
                        "client-default-on-read",
                        "'"
                            + label
                            + "' has [ClientDefault] on type '"
                            + type.Name
                            + "', which is reachable from a read (response, push, record type or closedUses) (OT-CAT-111)"
                    );
                }
                else if (!requestSet.Contains(type.Name))
                {
                    Fault(
                        OtsDiagnostics.ClientDefault,
                        member.Symbol,
                        "client-default-not-request",
                        "'"
                            + label
                            + "' has [ClientDefault] on type '"
                            + type.Name
                            + "', which is not reachable from any request (OT-CAT-111)"
                    );
                }
            }
        }
    }

    private void WalkOperationReachability(
        CatalogOperation op,
        HashSet<string> requestSet,
        HashSet<string> requestVisitedValue,
        HashSet<string> requestVisitedParent,
        HashSet<string> readSet,
        HashSet<string> readVisitedValue,
        HashSet<string> readVisitedParent
    )
    {
        if (op.Response is not null)
        {
            ValueWalkReachability(op.Response, readSet, readVisitedValue, readVisitedParent);
        }

        if (op.Shape == "push")
        {
            if (op.Request is not null)
            {
                ValueWalkReachability(op.Request, readSet, readVisitedValue, readVisitedParent);
            }

            foreach (var p in op.Parameters)
            {
                ValueWalkReachability(p.Type, readSet, readVisitedValue, readVisitedParent);
            }
        }
        else
        {
            if (op.Request is not null)
            {
                ValueWalkReachability(
                    op.Request,
                    requestSet,
                    requestVisitedValue,
                    requestVisitedParent
                );
            }

            foreach (var p in op.Parameters)
            {
                ValueWalkReachability(
                    p.Type,
                    requestSet,
                    requestVisitedValue,
                    requestVisitedParent
                );
            }
        }
    }

    private void ValueWalkReachability(
        TypeExpr expr,
        HashSet<string> reached,
        HashSet<string> visitedValue,
        HashSet<string> visitedParent
    )
    {
        switch (expr)
        {
            case ListExpr l:
                ValueWalkReachability(l.Item, reached, visitedValue, visitedParent);
                break;
            case MapExpr m:
                ValueWalkReachability(m.Value, reached, visitedValue, visitedParent);
                break;
            case NullableExpr n:
                ValueWalkReachability(n.Inner, reached, visitedValue, visitedParent);
                break;
            case NamedExpr named:
                if (_enums.Contains(named.Name))
                {
                    return;
                }

                if (_unions.TryGetValue(named.Name, out var union))
                {
                    reached.Add(union.Name);
                    if (visitedValue.Add(union.Name))
                    {
                        foreach (var m in union.Members)
                        {
                            ValueWalkReachability(m.Type, reached, visitedValue, visitedParent);
                        }

                        foreach (var c in union.Cases)
                        {
                            ValueWalkReachability(
                                new NamedExpr(c.Type, []),
                                reached,
                                visitedValue,
                                visitedParent
                            );
                        }
                    }

                    return;
                }

                if (_objects.TryGetValue(named.Name, out var obj))
                {
                    reached.Add(obj.Name);
                    if (visitedValue.Add(named.Text))
                    {
                        var bindings = new Dictionary<string, TypeExpr>(StringComparer.Ordinal);
                        if (obj.Parameters.Count == named.Arguments.Count)
                        {
                            for (var i = 0; i < obj.Parameters.Count; i++)
                            {
                                bindings[obj.Parameters[i]] = named.Arguments[i];
                            }
                        }

                        foreach (var m in obj.Members)
                        {
                            ValueWalkReachability(
                                bindings.Count > 0 ? m.Type.Substitute(bindings) : m.Type,
                                reached,
                                visitedValue,
                                visitedParent
                            );
                        }

                        if (obj.Parent is not null)
                        {
                            ParentWalkReachability(
                                bindings.Count > 0 ? obj.Parent.Substitute(bindings) : obj.Parent,
                                reached,
                                visitedValue,
                                visitedParent
                            );
                        }
                    }
                }

                break;
            default:
                break;
        }
    }

    private void ParentWalkReachability(
        TypeExpr expr,
        HashSet<string> reached,
        HashSet<string> visitedValue,
        HashSet<string> visitedParent
    )
    {
        if (expr is not NamedExpr named)
        {
            return;
        }

        if (_unions.TryGetValue(named.Name, out var union))
        {
            reached.Add(union.Name);
            if (visitedParent.Add(union.Name))
            {
                foreach (var m in union.Members)
                {
                    ValueWalkReachability(m.Type, reached, visitedValue, visitedParent);
                }
            }

            return;
        }

        ValueWalkReachability(named, reached, visitedValue, visitedParent);
    }

    private static bool IsReservedRoute(
        string foldedRoute,
        HashSet<string> reservedRoutes,
        HashSet<int> reservedLengths
    )
    {
        if (reservedRoutes.Contains(foldedRoute))
        {
            return true;
        }

        foreach (var len in reservedLengths)
        {
            if (
                foldedRoute.Length > len
                && foldedRoute[len] == '/'
                && reservedRoutes.Contains(foldedRoute.Substring(0, len))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsId(string text)
    {
        if (text.Length == 0 || text[0] < 'a' || text[0] > 'z')
        {
            return false;
        }

        var prevHyphen = false;
        for (var i = 1; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '-')
            {
                if (prevHyphen || i == text.Length - 1)
                {
                    return false;
                }

                prevHyphen = true;
            }
            else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                prevHyphen = false;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPathParameterName(string text)
    {
        if (text.Length == 0 || text[0] < 'a' || text[0] > 'z')
        {
            return false;
        }

        for (var i = 1; i < text.Length; i++)
        {
            if (!IsAsciiLetterOrDigit(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRoleName(string text)
    {
        if (text.Length == 0 || !IsAsciiLetter(text[0]))
        {
            return false;
        }

        for (var i = 1; i < text.Length; i++)
        {
            var c = text[i];
            if (!(IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }
}
