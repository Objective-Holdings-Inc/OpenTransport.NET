// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;

namespace OpenTransport.ClientGenerator.Emit;

internal static partial class ServiceEmitter
{
    /// <summary>A catalog construct this generator cannot emit faithfully.</summary>
    public const string UNSUPPORTED_CODE = "OTG0012";

    /// <summary>A generated identifier collides with a parameter or another generated name.</summary>
    public const string IDENTIFIER_CODE = "OTG0013";

    private static readonly HashSet<string> ReservedParameters = new(StringComparer.Ordinal)
    {
        "call",
        "cancellationToken",
        "request",
        "operation",
        "stream",
        "item",
        "requestBytes",
        "raw",
        "messages",
        "incoming",
        "payload",
        "reason",
        "frame",
        "consumed",
        "ct",
        "response",
        "send",
        "incomingFault",
        "incomingEnded",
        "ex",
        "bytes",
        "message",
        "end",
        "outgoing",
        "outgoingItem",
    };

    /// <summary>
    /// Generator findings for a catalog that already passed the catalog rules: unsupported constructs and
    /// identifier collisions. A non-empty list means the run must write nothing.
    /// </summary>
    public static IReadOnlyList<Finding> Findings(CatalogModel model)
    {
        var findings = new List<Finding>();
        foreach (var service in model.Services)
        {
            var constants = new Dictionary<string, string>(StringComparer.Ordinal);
            var pushMethods = new Dictionary<string, string>(StringComparer.Ordinal);
            CheckServiceOperations(
                model,
                service,
                service.Operations,
                hub: null,
                findings,
                constants
            );
            foreach (var hub in service.Hubs)
            {
                CheckServiceOperations(model, service, hub.Operations, hub, findings, constants);
                var hubConst = HubPathConst(hub.Id);
                AddUnique(constants, hubConst, $"hub '{hub.Id}' path", findings, IDENTIFIER_CODE);
                if (HubHasPush(hub))
                {
                    AddUnique(
                        constants,
                        HubClientConst(hub.Id),
                        $"hub '{hub.Id}' client channel",
                        findings,
                        IDENTIFIER_CODE
                    );
                }

                foreach (var op in hub.Operations.Where(o => o.Shape == "push" && o.OnSession))
                {
                    var method = PushMethodName(hub.Id, op.Name);
                    if (!pushMethods.TryAdd(method, op.Name))
                    {
                        findings.Add(
                            new Finding(
                                IDENTIFIER_CODE,
                                Pointer(service, hub, op),
                                $"generated-identifier-collision: push method '{method}' of operation '{op.Name}' on hub '{hub.Id}' collides with '{pushMethods[method]}'"
                            )
                        );
                    }
                }
            }
        }

        return findings;
    }

    private static void CheckServiceOperations(
        CatalogModel model,
        ServiceDecl service,
        IReadOnlyList<OperationDecl> operations,
        HubDecl? hub,
        List<Finding> findings,
        Dictionary<string, string> constants
    )
    {
        foreach (var op in operations.Where(o => o.OnSession))
        {
            var pointer = Pointer(service, hub, op);
            if (op.Request is { } request && !CanWire(request))
            {
                findings.Add(
                    new Finding(
                        UNSUPPORTED_CODE,
                        pointer + "/request",
                        $"unsupported-construct: operation '{op.Name}' request type '{request}' cannot be encoded by this generator"
                    )
                );
            }

            if (op.Shape != "file-download" && !CanWire(op.Response))
            {
                findings.Add(
                    new Finding(
                        UNSUPPORTED_CODE,
                        pointer + "/response",
                        $"unsupported-construct: operation '{op.Name}' response type '{op.Response}' cannot be encoded by this generator"
                    )
                );
            }

            var recordOpen = hub?.Record is not null && op.Name == "Open" && op.Shape == "duplex";
            foreach (var parameter in op.Parameters)
            {
                if (SlotOf(parameter.Type, recordOpen, model) is null)
                {
                    findings.Add(
                        new Finding(
                            UNSUPPORTED_CODE,
                            pointer + "/parameters",
                            $"unsupported-construct: operation '{op.Name}' path parameter '{parameter.Name}' of type '{parameter.Type}' cannot be slotted"
                        )
                    );
                }

                if (ReservedParameters.Contains(parameter.Name))
                {
                    findings.Add(
                        new Finding(
                            IDENTIFIER_CODE,
                            pointer + "/parameters",
                            $"generated-identifier-collision: operation '{op.Name}' parameter '{parameter.Name}' collides with a generated local or method parameter"
                        )
                    );
                }
            }

            AddUnique(
                constants,
                ConstName(hub?.Id, op.Name),
                $"operation '{op.Name}'",
                findings,
                IDENTIFIER_CODE
            );
        }
    }

    private static void AddUnique(
        Dictionary<string, string> seen,
        string name,
        string owner,
        List<Finding> findings,
        string code
    )
    {
        if (!seen.TryAdd(name, owner))
        {
            findings.Add(
                new Finding(
                    code,
                    string.Empty,
                    $"generated-identifier-collision: constant '{name}' of {owner} collides with {seen[name]}"
                )
            );
        }
    }

    private static string Pointer(ServiceDecl service, HubDecl? hub, OperationDecl op) =>
        hub is null
            ? $"/services/{service.Id}/operations/{op.Name}"
            : $"/services/{service.Id}/hubs/{hub.Id}/operations/{op.Name}";

    private static bool HubHasPush(HubDecl hub) =>
        hub.Operations.Any(o => o.Shape == "push" && o.OnSession);

    private static string ConstName(string? hubId, string operation) =>
        hubId is null ? "Op_" + operation : "Op_" + ServiceModel.Pascal(hubId) + "_" + operation;

    private static string HubPathConst(string hubId) => "HubPath_" + ServiceModel.Pascal(hubId);

    private static string HubClientConst(string hubId) => "HubClient_" + ServiceModel.Pascal(hubId);

    private static string PushMethodName(string hubId, string operation) =>
        "Push_" + ServiceModel.Pascal(hubId) + "_" + Ident(operation) + "Async";

    /// <summary>Unique when <see cref="HubClientConst"/> is, which the findings check.</summary>
    private static string ClientReadyMethodName(string hubId) =>
        "WhenClientReady_" + ServiceModel.Pascal(hubId) + "Async";

    private static bool CanWire(string? expression)
    {
        if (expression is null)
        {
            return true;
        }

        var parsed = TypeExpressions.TryParse(expression, out _);
        return parsed switch
        {
            KindExpr { Kind: "json" } => true,
            KindExpr kind => PrimitiveWire(kind.Kind) is not null,
            NamedExpr { Args.Count: 0 } => true,
            _ => false,
        };
    }

    private static (string Method, bool ReturnsReason)? PrimitiveWire(string kind) =>
        kind switch
        {
            "boolean" => ("WriteBoolean", false),
            "int8" => ("WriteInt8", false),
            "int16" => ("WriteInt16", false),
            "int32" => ("WriteInt32", false),
            "int64" => ("WriteInt64", false),
            "int128" => ("WriteInt128", false),
            "uint8" => ("WriteUInt8", false),
            "uint16" => ("WriteUInt16", false),
            "uint32" => ("WriteUInt32", false),
            "uint64" => ("WriteUInt64", false),
            "uint128" => ("WriteUInt128", false),
            "string" => ("WriteString", true),
            "uuid" => ("WriteUuid", false),
            "date" => ("WriteDate", false),
            "time" => ("WriteTime", true),
            "datetime" => ("WriteDateTime", true),
            "bytes" => ("WriteBytes", false),
            "binary16" => ("WriteBinary16", true),
            "binary32" => ("WriteBinary32", true),
            "binary64" => ("WriteBinary64", true),
            "binary128" => ("WriteBinary128", true),
            "decimal32" => ("WriteDecimal32", true),
            "decimal64" => ("WriteDecimal64", true),
            "decimal128" => ("WriteDecimal128", true),
            _ => null,
        };

    private static string? PrimitiveReadMethod(string kind) =>
        kind switch
        {
            "boolean" => "ReadBoolean",
            "int8" => "ReadInt8",
            "int16" => "ReadInt16",
            "int32" => "ReadInt32",
            "int64" => "ReadInt64",
            "int128" => "ReadInt128",
            "uint8" => "ReadUInt8",
            "uint16" => "ReadUInt16",
            "uint32" => "ReadUInt32",
            "uint64" => "ReadUInt64",
            "uint128" => "ReadUInt128",
            "uuid" => "ReadUuid",
            "date" => "ReadDate",
            "time" => "ReadTime",
            "datetime" => "ReadDateTime",
            "bytes" => "ReadBytes",
            "binary16" => "ReadBinary16",
            "binary32" => "ReadBinary32",
            "binary64" => "ReadBinary64",
            "binary128" => "ReadBinary128",
            "decimal32" => "ReadDecimal32",
            "decimal64" => "ReadDecimal64",
            "decimal128" => "ReadDecimal128",
            _ => null,
        };

    private readonly record struct SlotInfo(SlotKindName Kind, string? EnumName);

    private static SlotInfo? SlotOf(string type, bool recordOpenId, CatalogModel model)
    {
        if (recordOpenId)
        {
            return new SlotInfo(SlotKindName.NullableUuid, null);
        }

        var fromKind = type switch
        {
            "uuid" => SlotKindName.Uuid,
            "boolean" => SlotKindName.Boolean,
            "int8" => SlotKindName.Int8,
            "int16" => SlotKindName.Int16,
            "int32" => SlotKindName.Int32,
            "int64" => SlotKindName.Int64,
            "int128" => SlotKindName.Int128,
            "uint8" => SlotKindName.UInt8,
            "uint16" => SlotKindName.UInt16,
            "uint32" => SlotKindName.UInt32,
            "uint64" => SlotKindName.UInt64,
            "uint128" => SlotKindName.UInt128,
            "date" => SlotKindName.Date,
            "time" => SlotKindName.Time,
            "datetime" => SlotKindName.DateTime,
            "string" => SlotKindName.String,
            _ => (SlotKindName?)null,
        };
        if (fromKind is not null)
        {
            return new SlotInfo(fromKind.Value, null);
        }

        var enumDecl = model.Enums.FirstOrDefault(e =>
            string.Equals(e.Name, type, StringComparison.Ordinal)
        );
        if (enumDecl is not null)
        {
            return new SlotInfo(
                EnumSlot(enumDecl.Underlying),
                CSharpTypes.Qualify(enumDecl.Name, model.TypesNamespace)
            );
        }

        return null;
    }

    private static SlotKindName EnumSlot(string underlying) =>
        underlying switch
        {
            "int8" => SlotKindName.Int8,
            "int16" => SlotKindName.Int16,
            "int64" => SlotKindName.Int64,
            "int128" => SlotKindName.Int128,
            "uint8" => SlotKindName.UInt8,
            "uint16" => SlotKindName.UInt16,
            "uint32" => SlotKindName.UInt32,
            "uint64" => SlotKindName.UInt64,
            "uint128" => SlotKindName.UInt128,
            _ => SlotKindName.Int32,
        };

    private static string EnumUnderlying(SlotInfo info) =>
        info.Kind switch
        {
            SlotKindName.Int8 => "int8",
            SlotKindName.Int16 => "int16",
            SlotKindName.Int64 => "int64",
            SlotKindName.Int128 => "int128",
            SlotKindName.UInt8 => "uint8",
            SlotKindName.UInt16 => "uint16",
            SlotKindName.UInt32 => "uint32",
            SlotKindName.UInt64 => "uint64",
            SlotKindName.UInt128 => "uint128",
            _ => "int32",
        };

    private static string SlotValueType(SlotKindName kind) =>
        kind switch
        {
            SlotKindName.Uuid => "UuidValue",
            SlotKindName.Boolean => "BooleanValue",
            SlotKindName.Int8 => "Int8Value",
            SlotKindName.Int16 => "Int16Value",
            SlotKindName.Int32 => "Int32Value",
            SlotKindName.Int64 => "Int64Value",
            SlotKindName.Int128 => "Int128Value",
            SlotKindName.UInt8 => "UInt8Value",
            SlotKindName.UInt16 => "UInt16Value",
            SlotKindName.UInt32 => "UInt32Value",
            SlotKindName.UInt64 => "UInt64Value",
            SlotKindName.UInt128 => "UInt128Value",
            SlotKindName.Date => "DateValue",
            SlotKindName.Time => "TimeValue",
            SlotKindName.DateTime => "DateTimeValue",
            SlotKindName.String => "StringValue",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
}
