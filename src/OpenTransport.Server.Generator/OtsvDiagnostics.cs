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
