using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// Marks a class as an OpenTransport hub owned by a service (OT-CAT-070).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class OpenTransportHubAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportHubAttribute"/>.</summary>
    /// <param name="service">The owning service type marked with <see cref="OpenTransportServiceAttribute"/>.</param>
    /// <param name="id">The hub identifier, unique within its service (OT-CAT-010).</param>
    /// <param name="pattern">The non-empty path pattern segment of the hub (OT-CAT-070).</param>
    public OpenTransportHubAttribute(Type service, string id, string pattern)
    {
        Service = service;
        Id = id;
        Pattern = pattern;
    }

    /// <summary>The owning service type.</summary>
    public Type Service { get; }

    /// <summary>The hub identifier.</summary>
    public string Id { get; }

    /// <summary>The hub path pattern.</summary>
    public string Pattern { get; }

    /// <summary>
    /// Optional roles override for this hub and its client channel (OT-CAT-121).
    /// Omitting this property inherits the owning service's roles; setting it to <see langword="null"/> marks the hub anonymous (OT-CAT-120).
    /// </summary>
    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "C# attribute named parameters only permit single-dimensional arrays."
    )]
    public string[]? Roles { get; set; }

    /// <summary>Optional human-readable description of the hub (OT-CAT-011).</summary>
    public string? Description { get; set; }

    /// <summary>Optional obsolescence message naming the replacement (OT-CAT-011).</summary>
    public string? Obsolete { get; set; }

    /// <summary>
    /// When <see langword="true"/>, unary session operations targeting the same hub instance execute strictly
    /// one at a time in the generated dispatcher. Defaults to <see langword="false"/> (concurrent execution).
    /// Streaming operations, file transfers (<c>file-download</c>, <c>file-upload</c>), and push channels are
    /// not gated; REST requests resolve a separate hub instance per request scope.
    /// </summary>
    public bool SequentialUnaryCalls { get; set; }
}
