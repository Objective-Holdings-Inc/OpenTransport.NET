using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// Marks a method on a hub class as an OpenTransport operation (OT-CAT-060 to 064).
/// Single service operations are declared as classes marked with <see cref="OpenTransportEndpointAttribute"/> and a <c>HandleAsync</c> method.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class OpenTransportOperationAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportOperationAttribute"/>.</summary>
    /// <param name="name">The PascalCase operation name (OT-CAT-010).</param>
    /// <param name="pattern">The operation path pattern segment; empty means exactly the parent path (OT-CAT-070).</param>
    public OpenTransportOperationAttribute(string name, string pattern)
    {
        Name = name;
        Pattern = pattern;
    }

    /// <summary>The operation name.</summary>
    public string Name { get; }

    /// <summary>The operation path pattern segment.</summary>
    public string Pattern { get; }

    /// <summary>The HTTP method for REST projection; required iff <see cref="OpenTransportTransports.Rest"/> is included (OT-CAT-060).</summary>
    public OpenTransportMethod Method { get; set; }

    /// <summary>The transports serving this operation (OT-CAT-061).</summary>
    public OpenTransportTransports Transports { get; set; }

    /// <summary>The declared HTTP problem statuses from the OT-CAT-063 vocabulary.</summary>
    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "C# attribute named parameters only permit single-dimensional arrays."
    )]
    public int[] Problems { get; set; } = [];

    /// <summary>
    /// Optional security roles override (OT-CAT-120 to 122).
    /// Omitting this property inherits the enclosing hub's roles; setting it to an empty array is deny-all;
    /// setting it to <see langword="null"/> marks the operation anonymous (refused on push and record-hub operations).
    /// </summary>
    [SuppressMessage(
        "Performance",
        "CA1819:Properties should not return arrays",
        Justification = "C# attribute named parameters only permit single-dimensional arrays."
    )]
    public string[]? Roles { get; set; }

    /// <summary>Optional single-line summary of the operation (OT-CAT-011).</summary>
    public string? Summary { get; set; }

    /// <summary>Optional human-readable description of the operation (OT-CAT-011).</summary>
    public string? Description { get; set; }

    /// <summary>Optional obsolescence message naming the replacement (OT-CAT-011).</summary>
    public string? Obsolete { get; set; }
}
