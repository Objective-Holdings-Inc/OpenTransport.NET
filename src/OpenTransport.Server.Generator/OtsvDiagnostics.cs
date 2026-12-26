using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Server.Generator;

/// <summary>The <c>OTSV</c> diagnostics of <c>OpenTransport.Server.Generator</c>.</summary>
internal static class OtsvDiagnostics
{
    private const string CATEGORY = "OpenTransport.Server";
    private static readonly List<DiagnosticDescriptor> _all = [];

    /// <summary>An OpenTransport server authoring attribute is misplaced or carries a non-constant argument.</summary>
    internal static readonly DiagnosticDescriptor InvalidAttribute = Create(
        "OTSV0002",
        "An OpenTransport server attribute is not valid",
        "invalid-server-attribute: {0}"
    );

    /// <summary>An operation or push method signature cannot be analyzed statically.</summary>
    internal static readonly DiagnosticDescriptor InvalidSignature = Create(
        "OTSV0003",
        "An OpenTransport operation or push signature is not valid",
        "invalid-operation-signature: {0}"
    );

    /// <summary>An assembly-level <c>[OpenTransportImport]</c> attribute is not valid.</summary>
    internal static readonly DiagnosticDescriptor InvalidServiceImport = Create(
        "OTSV0004",
        "An OpenTransport service import is not valid",
        "invalid-service-import: {0}"
    );

    /// <summary>A type emitted via <c>global::</c> is ambiguous across assemblies or only reachable through an extern alias.</summary>
    internal static readonly DiagnosticDescriptor AmbiguousSymbolName = Create(
        "OTSV0005",
        "An OpenTransport symbol name is ambiguous or not globally addressable",
        "ambiguous-symbol-name: {0}"
    );

    /// <summary>An imported hub declares <c>[OpenTransportPush]</c> operations but does not implement <c>IOpenTransportSessionBoundHub</c>.</summary>
    internal static readonly DiagnosticDescriptor UnboundPushHub = Create(
        "OTSV0006",
        "An imported push-capable hub does not implement IOpenTransportSessionBoundHub",
        "unbound-push-hub: {0}"
    );

    internal static IReadOnlyList<DiagnosticDescriptor> All => _all;

    private static DiagnosticDescriptor Create(string id, string title, string messageFormat)
    {
        var descriptor = new DiagnosticDescriptor(
            id,
            title,
            messageFormat,
            CATEGORY,
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            helpLinkUri: "https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/docs/diagnostics.md#"
                + "otsv"
                + id.Substring(4)
        );
        _all.Add(descriptor);
        return descriptor;
    }
}
