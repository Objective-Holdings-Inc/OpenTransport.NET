using System;

namespace OpenTransport.Session;

/// <summary>
/// Opts an assembly into the composition of a service: <c>OpenTransport.Server.Generator</c> composes the endpoints and
/// hubs of <see cref="Service"/> that the assembly of <see cref="AssemblyMarker"/> declares. Nothing is composed from an
/// assembly that no import names; a host is warned about its endpoints and hubs (<c>OTSV0009</c>) unless a referenced
/// library already composes them.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, Inherited = false, AllowMultiple = true)]
public sealed class OpenTransportImportAttribute : Attribute
{
    /// <summary>Initializes a new instance of <see cref="OpenTransportImportAttribute"/>.</summary>
    /// <param name="service">The service type marked with <see cref="OpenTransportServiceAttribute"/>.</param>
    /// <param name="assemblyMarker">Any type of the referenced assembly to import.</param>
    public OpenTransportImportAttribute(Type service, Type assemblyMarker)
    {
        Service = service;
        AssemblyMarker = assemblyMarker;
    }

    /// <summary>The service whose endpoints and hubs are imported.</summary>
    public Type Service { get; }

    /// <summary>A type of the imported assembly.</summary>
    public Type AssemblyMarker { get; }
}
