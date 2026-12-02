using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>One operation or client channel of the session's service, as the catalog describes it.</summary>
public sealed class OperationDescriptor
{
    /// <summary>Builds a descriptor.</summary>
    /// <param name="key">The composed path.</param>
    /// <param name="shape">The shape.</param>
    /// <param name="parameters">The parameters in catalog order.</param>
    /// <param name="roles">The effective <c>security.roles</c>; empty means no role gate (OT-SES-312).</param>
    public OperationDescriptor(
        string key,
        CallShape shape,
        IReadOnlyList<ParameterSlot> parameters,
        IReadOnlyList<string> roles
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(roles);
        Key = key;
        Shape = shape;
        Parameters = parameters;
        Roles = roles;
    }

    /// <summary>The composed path.</summary>
    public string Key { get; }

    /// <summary>The shape.</summary>
    public CallShape Shape { get; }

    /// <summary>The parameters in catalog order.</summary>
    public IReadOnlyList<ParameterSlot> Parameters { get; }

    /// <summary>The effective roles; empty means no role gate.</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>Whether this stream lives on across a refresh and must be re-judged (OT-SES-253).</summary>
    public bool IsLongLived =>
        Shape is CallShape.ServerStream or CallShape.Duplex or CallShape.ClientChannel;
}

/// <summary>The operations of one service mount.</summary>
public interface IOperationCatalog
{
    /// <summary>The catalog <c>info.version</c> the server writes in <c>HELLO</c>.</summary>
    string Version { get; }

    /// <summary>Looks up an operation key byte for byte (OT-SES-301).</summary>
    /// <param name="key">The key.</param>
    /// <param name="operation">The descriptor when found.</param>
    /// <returns><see langword="true"/> when the key names an operation of this service.</returns>
    bool TryGet(string key, out OperationDescriptor? operation);
}
