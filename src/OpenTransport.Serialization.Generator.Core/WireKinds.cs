namespace OpenTransport.Serialization.Generator;

/// <summary>The names the runtime and the slot table use for a <see cref="WireKind"/>.</summary>
internal static class WireKinds
{
    /// <summary>The name in the runtime's members (<c>ReadInt32</c>, <c>WriteUInt8</c>, <c>ReadBinary16</c>): the slot id in Pascal case.</summary>
    internal static string RuntimeName(this WireKind kind)
    {
        switch (kind)
        {
            case WireKind.Integer8:
                return "Int8";
            case WireKind.Integer16:
                return "Int16";
            case WireKind.Integer32:
                return "Int32";
            case WireKind.Integer64:
                return "Int64";
            case WireKind.Integer128:
                return "Int128";
            case WireKind.Unsigned8:
                return "UInt8";
            case WireKind.Unsigned16:
                return "UInt16";
            case WireKind.Unsigned32:
                return "UInt32";
            case WireKind.Unsigned64:
                return "UInt64";
            case WireKind.Unsigned128:
                return "UInt128";
            case WireKind.Text:
                return "String";
            default:
                return kind.ToString();
        }
    }
}
