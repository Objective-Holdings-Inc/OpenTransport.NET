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

    /// <summary>An <c>[assembly: OpenTransportImport]</c> does not name a service and a referenced assembly.</summary>
    internal static readonly DiagnosticDescriptor InvalidImport = Create(
        "OTSV0004",
        "An OpenTransport import is not valid",
        "invalid-import: {0}"
    );

    /// <summary>An import contributes nothing to its service.</summary>
    internal static readonly DiagnosticDescriptor DeadImport = Create(
        "OTSV0005",
        "An OpenTransport import contributes nothing",
        "dead-import: {0}"
    );

    /// <summary>One service imports one assembly twice.</summary>
    internal static readonly DiagnosticDescriptor DuplicateImport = Create(
        "OTSV0006",
        "An OpenTransport import is declared twice",
        "duplicate-import: {0}"
    );

    /// <summary>Generated code cannot name a type through <c>global::</c>.</summary>
    internal static readonly DiagnosticDescriptor AmbiguousTypeName = Create(
        "OTSV0007",
        "Generated code cannot name a type uniquely",
        "ambiguous-type-name: {0}"
    );

    /// <summary>A push hub cannot be bound to a session by the generated host.</summary>
    internal static readonly DiagnosticDescriptor UnboundPushHub = Create(
        "OTSV0008",
        "An OpenTransport push hub cannot be bound to a session",
        "unbound-push-hub: {0}"
    );

    /// <summary>A host references endpoints or hubs that no import composes.</summary>
    internal static readonly DiagnosticDescriptor UnimportedAssembly = Create(
        "OTSV0009",
        "A referenced assembly with endpoints or hubs is not imported",
        "unimported-assembly: {0}",
        DiagnosticSeverity.Warning
    );

    /// <summary>An operation or push attribute sits on a non-hub base class that no hub in this compilation derives from.</summary>
    internal static readonly DiagnosticDescriptor UninheritedHubMember = Create(
        "OTSV0010",
        "An OpenTransport operation or push on a non-hub base class is not inherited by any hub in this compilation",
        "uninherited-hub-member: {0}",
        DiagnosticSeverity.Warning
    );

    internal static IReadOnlyList<DiagnosticDescriptor> All => _all;

    private static DiagnosticDescriptor Create(
        string id,
        string title,
        string messageFormat,
        DiagnosticSeverity severity = DiagnosticSeverity.Error
    )
    {
        var descriptor = new DiagnosticDescriptor(
            id,
            title,
            messageFormat,
            CATEGORY,
            severity,
            isEnabledByDefault: true,
            helpLinkUri: "https://github.com/Objective-Holdings-Inc/OpenTransport.NET/blob/main/docs/diagnostics.md#"
                + "otsv"
                + id.Substring(4)
        );
        _all.Add(descriptor);
        return descriptor;
    }
}
