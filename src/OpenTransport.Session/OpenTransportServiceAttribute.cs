using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// Marks a class as an OpenTransport service owning single endpoints and hubs (OT-CAT-070).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class OpenTransportServiceAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportServiceAttribute"/>.</summary>
    /// <param name="id">The service identifier, lowercase words joined by hyphens (OT-CAT-010).</param>
    /// <param name="pattern">Optional path prefix shared by every operation of the service (OT-CAT-070).</param>
    /// <param name="mount">Optional relative WebTransport session mount path; WebSocket uses <c>&lt;mount&gt;-ws</c> (OT-CAT-070).</param>
    public OpenTransportServiceAttribute(string id, string? pattern = null, string? mount = null)
    {
        Id = id;
        Pattern = pattern;
        Mount = mount;
    }

    /// <summary>The service identifier.</summary>
    public string Id { get; }

    /// <summary>The optional path prefix of the service.</summary>
    public string? Pattern { get; }

    /// <summary>The optional relative session mount path of the service.</summary>
    public string? Mount { get; }

    /// <summary>
    /// The roles allowed to call operations of this service by default (OT-CAT-121).
    /// Empty (the default) is fail-closed deny-all; <see langword="null"/> marks the service anonymous (format
    /// <c>1.1</c>, OT-CAT-120).
    /// </summary>
    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "C# attribute named parameters only permit single-dimensional arrays."
    )]
    public string[] Roles { get; set; } = [];

    /// <summary>Optional human-readable description of the service (OT-CAT-011).</summary>
    public string? Description { get; set; }

    /// <summary>Optional obsolescence message naming the replacement (OT-CAT-011).</summary>
    public string? Obsolete { get; set; }
}
