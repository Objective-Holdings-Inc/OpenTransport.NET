using System;

namespace OpenTransport.Session;

/// <summary>
/// Marks a method on a hub class as a server-initiated push operation (OT-CAT-060, 061).
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class OpenTransportPushAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportPushAttribute"/>.</summary>
    /// <param name="name">The PascalCase push operation name (OT-CAT-010).</param>
    /// <param name="pattern">The push path pattern segment (OT-CAT-070).</param>
    public OpenTransportPushAttribute(string name, string pattern)
    {
        Name = name;
        Pattern = pattern;
    }

    /// <summary>The push operation name.</summary>
    public string Name { get; }

    /// <summary>The push path pattern segment.</summary>
    public string Pattern { get; }

    /// <summary>Optional single-line summary of the push operation (OT-CAT-011).</summary>
    public string? Summary { get; set; }

    /// <summary>Optional human-readable description of the push operation (OT-CAT-011).</summary>
    public string? Description { get; set; }

    /// <summary>Optional obsolescence message naming the replacement (OT-CAT-011).</summary>
    public string? Obsolete { get; set; }
}
