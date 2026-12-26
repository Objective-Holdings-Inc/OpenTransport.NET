using System;

namespace OpenTransport.Session;

/// <summary>
/// Explicitly imports OpenTransport endpoints, hubs, and record hubs targeting <see cref="Service"/>
/// from the referenced assembly named <see cref="AssemblyName"/> into this compilation's service composition.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class OpenTransportImportAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportImportAttribute"/>.</summary>
    /// <param name="service">The <c>[OpenTransportService]</c> class to compose into this compilation.</param>
    /// <param name="assemblyName">The simple assembly name of the referenced assembly whose authoring types targeting <paramref name="service"/> are imported.</param>
    public OpenTransportImportAttribute(Type service, string assemblyName)
    {
        Service = service;
        AssemblyName = assemblyName;
    }

    /// <summary>The <c>[OpenTransportService]</c> class being composed.</summary>
    public Type Service { get; }

    /// <summary>The simple assembly name of the referenced assembly to import authoring types from.</summary>
    public string AssemblyName { get; }
}
