using System;

namespace OpenTransport.Serialization;

/// <summary>
/// Marks a request member whose initializer is a client constructor constant (<c>clientDefault</c>, OT-CAT-110).
/// The attribute takes no argument: the constant is the property initializer or the positional-record parameter default.
/// It changes no wire form; the writer still writes the member and a reader still requires it (OT-WIRE-551, 552).
/// </summary>
[AttributeUsage(
    AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter,
    Inherited = false,
    AllowMultiple = false
)]
public sealed class ClientDefaultAttribute : Attribute { }
