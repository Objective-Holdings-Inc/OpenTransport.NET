using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

internal static partial class ServerDispatchEmitter
{
    private static List<ITypeSymbol> TypesOf(IEnumerable<SessionOp> ops)
    {
        var types = new List<ITypeSymbol>();
        foreach (var op in ops)
        {
            if (op.Operation.Request is { } request)
            {
                types.Add(request);
            }

            types.Add(op.Operation.Response);
        }

        return DistinctTypes(types);
    }

    private static List<ITypeSymbol> DistinctTypes(IEnumerable<ITypeSymbol> types)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ITypeSymbol>();
        foreach (var type in types.OrderBy(TypeName, StringComparer.Ordinal))
        {
            if (seen.Add(TypeName(type)))
            {
                list.Add(type);
            }
        }

        return list;
    }

    private static void WireHelpers(CodeWriter code, IReadOnlyList<ITypeSymbol> types)
    {
        foreach (var type in types)
        {
            WriteReadPair(code, type, TypeName(type));
        }
    }

    private static void WriteReadPair(CodeWriter code, ITypeSymbol type, string csharp)
    {
        WriteCodecWrite(code, "Write", type, csharp);
        WriteCodecRead(code, "Read", type, csharp);
    }

    private static void WriteCodecWrite(
        CodeWriter code,
        string name,
        ITypeSymbol type,
        string csharp
    )
    {
        code.Open(
            $"private static {Ser}.WireReason {name}({S}.SessionCodecKind codec, {Buffers}.IBufferWriter<byte> output, {csharp} value)"
        );
        if (IsByteArray(type))
        {
            PrimitiveBytesWrite(code);
        }
        else if (
            type.TypeKind
            is TypeKind.Class
                or TypeKind.Struct
                or TypeKind.Interface
                or TypeKind.Enum
        )
        {
            var named = type as INamedTypeSymbol;
            var scalar = named is null ? null : TypeWalker.ScalarKind(named);
            if (type.SpecialType == SpecialType.System_String)
            {
                code.Open("if (value is null)");
                code.Line($"return {Ser}.WireReason.NullNotAllowed;");
                code.Close();
                PrimitiveWriteBody(code, "WriteString", true);
            }
            else if (type.SpecialType == SpecialType.System_Decimal)
            {
                PrimitiveWriteBody(code, "WriteSystemDecimal", true);
            }
            else if (scalar == WireKind.Duration)
            {
                PrimitiveDurationWrite(code);
            }
            else if (scalar == WireKind.Uri)
            {
                code.Open("if (value is null)");
                code.Line($"return {Ser}.WireReason.NullNotAllowed;");
                code.Close();
                PrimitiveWriteBody(code, "WriteUri", true);
            }
            else if (scalar == WireKind.Json)
            {
                PrimitiveJsonWrite(code);
            }
            else if (scalar is { } kind && PrimitiveWrite(kind) is { } primitive)
            {
                PrimitiveWriteBody(code, primitive.Method, primitive.ReturnsReason);
            }
            else
            {
                var codecName = CodecClassName(type);
                code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
                code.Line($"return {Gen}.{codecName}.MessagePack.Write(value, output);");
                code.Close();
                code.Open($"if (codec == {S}.SessionCodecKind.Json)");
                code.Line($"return {Gen}.{codecName}.Json.Write(value, output);");
                code.Close();
                code.Line($"return {Ser}.WireReason.WrongType;");
            }
        }
        else
        {
            code.Line($"return {Ser}.WireReason.WrongType;");
        }

        code.Close();
    }

    private static void WriteCodecRead(
        CodeWriter code,
        string name,
        ITypeSymbol type,
        string csharp
    )
    {
        code.Open(
            $"private static {Ser}.WireReason {name}({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out {csharp} value)"
        );
        var named = type as INamedTypeSymbol;
        var scalar = named is null ? null : TypeWalker.ScalarKind(named);
        if (IsByteArray(type))
        {
            code.Line($"value = {Sys}.Array.Empty<byte>();");
            PrimitiveBytesRead(code);
        }
        else if (type.SpecialType == SpecialType.System_String)
        {
            code.Line("value = string.Empty;");
            PrimitiveStringRead(code);
        }
        else if (type.SpecialType == SpecialType.System_Decimal)
        {
            code.Line("value = default;");
            PrimitiveReadBody(code, "ReadSystemDecimal");
        }
        else if (scalar == WireKind.Duration)
        {
            code.Line("value = default;");
            PrimitiveDurationRead(code);
        }
        else if (scalar == WireKind.Uri)
        {
            code.Line("value = default!;");
            PrimitiveUriRead(code);
        }
        else if (scalar == WireKind.Json)
        {
            code.Line($"value = {Ser}.JsonNode.Null;");
            PrimitiveJsonRead(code);
        }
        else if (scalar is { } kind && PrimitiveRead(kind) is { } method)
        {
            code.Line("value = default!;");
            PrimitiveReadBody(code, method);
        }
        else
        {
            var codecName = CodecClassName(type);
            var isNullableOut = csharp.EndsWith("?", StringComparison.Ordinal);
            code.Line("value = default!;");
            code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
            NamedRead(code, csharp, codecName, isNullableOut);
            code.Close();
            code.Open($"if (codec == {S}.SessionCodecKind.Json)");
            NamedRead(code, csharp, codecName, isNullableOut, json: true);
            code.Close();
            code.Line($"return {Ser}.WireReason.WrongType;");
        }

        code.Close();
    }

    private static bool IsByteArray(ITypeSymbol type) =>
        type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte };

    private static string CodecClassName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && named.IsGenericType && !named.IsUnboundGenericType)
        {
            return TypeId(named.OriginalDefinition)
                + "Of"
                + string.Join("And", named.TypeArguments.Select(MangleCodecArgument))
                + "Codec";
        }

        return TypeId(type) + "Codec";
    }

    private static string TypeId(ITypeSymbol type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name.Substring(0, tick) : name;
    }

    private static string MangleCodecArgument(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return "String";
        }

        if (type is INamedTypeSymbol named)
        {
            var scalar = TypeWalker.ScalarKind(named);
            if (scalar is { } kind)
            {
                return kind.ToString();
            }

            if (named.IsGenericType && !named.IsUnboundGenericType)
            {
                var codec = CodecClassName(named);
                return codec.EndsWith("Codec", StringComparison.Ordinal)
                    ? codec.Substring(0, codec.Length - "Codec".Length)
                    : codec;
            }
        }

        return TypeId(type);
    }

    private static void NamedRead(
        CodeWriter code,
        string csharp,
        string codecName,
        bool nullableOut,
        bool json = false
    )
    {
        var wire = json ? "Json" : "MessagePack";
        if (nullableOut)
        {
            code.Line($"return {Gen}.{codecName}.{wire}.Read(input, out value);");
            return;
        }

        var inner = csharp.TrimEnd('?');
        code.Line($"{inner}? decoded;");
        code.Line($"var reason = {Gen}.{codecName}.{wire}.Read(input, out decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
    }

    private static (string Method, bool ReturnsReason)? PrimitiveWrite(WireKind kind) =>
        kind switch
        {
            WireKind.Boolean => ("WriteBoolean", false),
            WireKind.Integer8 => ("WriteInt8", false),
            WireKind.Integer16 => ("WriteInt16", false),
            WireKind.Integer32 => ("WriteInt32", false),
            WireKind.Integer64 => ("WriteInt64", false),
            WireKind.Integer128 => ("WriteInt128", false),
            WireKind.Unsigned8 => ("WriteUInt8", false),
            WireKind.Unsigned16 => ("WriteUInt16", false),
            WireKind.Unsigned32 => ("WriteUInt32", false),
            WireKind.Unsigned64 => ("WriteUInt64", false),
            WireKind.Unsigned128 => ("WriteUInt128", false),
            WireKind.Binary16 => ("WriteBinary16", true),
            WireKind.Binary32 => ("WriteBinary32", true),
            WireKind.Binary64 => ("WriteBinary64", true),
            WireKind.Binary128 => ("WriteBinary128", true),
            WireKind.Decimal32 => ("WriteDecimal32", true),
            WireKind.Decimal64 => ("WriteDecimal64", true),
            WireKind.Decimal128 => ("WriteDecimal128", true),
            WireKind.Uuid => ("WriteUuid", false),
            WireKind.Date => ("WriteDate", false),
            WireKind.Time => ("WriteTime", true),
            WireKind.DateTime => ("WriteDateTime", true),
            _ => null,
        };

    private static string? PrimitiveRead(WireKind kind) =>
        kind switch
        {
            WireKind.Boolean => "ReadBoolean",
            WireKind.Integer8 => "ReadInt8",
            WireKind.Integer16 => "ReadInt16",
            WireKind.Integer32 => "ReadInt32",
            WireKind.Integer64 => "ReadInt64",
            WireKind.Integer128 => "ReadInt128",
            WireKind.Unsigned8 => "ReadUInt8",
            WireKind.Unsigned16 => "ReadUInt16",
            WireKind.Unsigned32 => "ReadUInt32",
            WireKind.Unsigned64 => "ReadUInt64",
            WireKind.Unsigned128 => "ReadUInt128",
            WireKind.Binary16 => "ReadBinary16",
            WireKind.Binary32 => "ReadBinary32",
            WireKind.Binary64 => "ReadBinary64",
            WireKind.Binary128 => "ReadBinary128",
            WireKind.Decimal32 => "ReadDecimal32",
            WireKind.Decimal64 => "ReadDecimal64",
            WireKind.Decimal128 => "ReadDecimal128",
            WireKind.Uuid => "ReadUuid",
            WireKind.Date => "ReadDate",
            WireKind.Time => "ReadTime",
            WireKind.DateTime => "ReadDateTime",
            _ => null,
        };

    private static void PrimitiveWriteBody(CodeWriter code, string method, bool returnsReason)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        if (returnsReason)
        {
            code.Line($"return new {Ser}.MessagePackWriter(output).{method}(value);");
        }
        else
        {
            code.Line($"new {Ser}.MessagePackWriter(output).{method}(value);");
            code.Line($"return {Ser}.WireReason.None;");
        }

        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        if (returnsReason)
        {
            code.Line($"return new {Ser}.JsonWriter(output).{method}(value);");
        }
        else
        {
            code.Line($"new {Ser}.JsonWriter(output).{method}(value);");
            code.Line($"return {Ser}.WireReason.None;");
        }

        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveReadBody(CodeWriter code, string method)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line($"var reason = reader.{method}(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line($"var reason = reader.{method}(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveStringRead(CodeWriter code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadString(out var wire);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = wire.ToString();");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadString(out var wire);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = wire.ToString();");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveBytesWrite(CodeWriter code)
    {
        code.Open("if (value is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"new {Ser}.MessagePackWriter(output).WriteBytes(value);");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"new {Ser}.JsonWriter(output).WriteBytes(value);");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveBytesRead(CodeWriter code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadBytes(out var bytes);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = bytes.ToArray();");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadBytes(out byte[]? bytes);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (bytes is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = bytes;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveDurationWrite(CodeWriter code)
    {
        code.Line(
            $"var durationReason = {Ser}.WireDuration.TryFromTimeSpan(value, out var microseconds);"
        );
        code.Open($"if (durationReason != {Ser}.WireReason.None)");
        code.Line("return durationReason;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"new {Ser}.MessagePackWriter(output).WriteInt64(microseconds);");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"new {Ser}.JsonWriter(output).WriteInt64(microseconds);");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveDurationRead(CodeWriter code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadInt64(out var microseconds);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line($"reason = {Ser}.WireDuration.TryToTimeSpan(microseconds, out var duration);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = duration;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadInt64(out var microseconds);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line($"reason = {Ser}.WireDuration.TryToTimeSpan(microseconds, out var duration);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("value = duration;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveUriRead(CodeWriter code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line($"var reason = reader.ReadUri(out {Sys}.Uri? decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line($"var reason = reader.ReadUri(out {Sys}.Uri? decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveJsonWrite(CodeWriter code)
    {
        code.Line($"var node = value ?? {Ser}.JsonNode.Null;");
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"return new {Ser}.MessagePackWriter(output).WriteJsonValue(node);");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"return new {Ser}.JsonWriter(output).WriteJsonValue(node);");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private static void PrimitiveJsonRead(CodeWriter code)
    {
        code.Open($"if (codec == {S}.SessionCodecKind.MessagePack)");
        code.Line($"var reader = new {Ser}.MessagePackReader(input);");
        code.Line("var reason = reader.ReadJsonValue(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Open($"if (codec == {S}.SessionCodecKind.Json)");
        code.Line($"var reader = new {Ser}.JsonReader(input);");
        code.Line("var reason = reader.ReadJsonValue(out var decoded);");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Line("reason = reader.Finish();");
        code.Open($"if (reason != {Ser}.WireReason.None)");
        code.Line("return reason;");
        code.Close();
        code.Open("if (decoded is null)");
        code.Line($"return {Ser}.WireReason.NullNotAllowed;");
        code.Close();
        code.Line("value = decoded;");
        code.Line($"return {Ser}.WireReason.None;");
        code.Close();
        code.Line($"return {Ser}.WireReason.WrongType;");
    }

    private readonly struct SlotInfo
    {
        internal SlotInfo(string kind, string? enumName)
        {
            Kind = kind;
            EnumName = enumName;
        }

        internal string Kind { get; }

        internal string? EnumName { get; }
    }

    private static SlotInfo RequireSlot(ITypeSymbol type, bool recordOpenId)
    {
        var info = SlotOf(type, recordOpenId);
        if (info is null)
        {
            throw new InvalidOperationException(
                "Path parameter type '" + TypeName(type) + "' cannot be slotted."
            );
        }

        return info.Value;
    }

    private static SlotInfo? SlotOf(ITypeSymbol type, bool recordOpenId)
    {
        if (recordOpenId)
        {
            return new SlotInfo("NullableUuid", null);
        }

        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
        {
            var underlying = enumType.EnumUnderlyingType;
            var kind = underlying is null ? "Int32" : SlotKindName(underlying) ?? "Int32";
            return new SlotInfo(kind, TypeName(enumType));
        }

        var name = SlotKindName(type);
        return name is null ? null : new SlotInfo(name, null);
    }

    private static string? SlotKindName(ITypeSymbol type) =>
        type.SpecialType switch
        {
            SpecialType.System_Boolean => "Boolean",
            SpecialType.System_SByte => "Int8",
            SpecialType.System_Int16 => "Int16",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_Int64 => "Int64",
            SpecialType.System_Byte => "UInt8",
            SpecialType.System_UInt16 => "UInt16",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_String => "String",
            _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) switch
            {
                "global::System.Guid" => "Uuid",
                "global::System.DateOnly" => "Date",
                "global::System.TimeOnly" => "Time",
                "global::System.DateTimeOffset" => "DateTime",
                "global::System.Int128" => "Int128",
                "global::System.UInt128" => "UInt128",
                _ => null,
            },
        };

    private static void ReadSlot(CodeWriter code, string name, SlotInfo info)
    {
        if (info.Kind == "NullableUuid")
        {
            code.Line($"{Sys}.Guid? {name};");
            code.Open($"if ({name}Slot is {S}.SlotValue.UuidValue {name}Uuid)");
            code.Line($"{name} = {name}Uuid.Value;");
            code.Close();
            code.Open($"else if ({name}Slot is {S}.SlotValue.NullValue)");
            code.Line($"{name} = null;");
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode({Ser}.WireReason.WrongType)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            return;
        }

        var pattern = $"{S}.SlotValue.{info.Kind}Value {name}Value";
        code.Open($"if ({name}Slot is not {pattern})");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode({name}Slot is {S}.SlotValue.NullValue ? {Ser}.WireReason.NullNotAllowed : {Ser}.WireReason.WrongType)), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        if (info.EnumName is { } enumName)
        {
            code.Line($"var {name} = ({enumName}){name}Value.Value;");
            return;
        }

        code.Line($"var {name} = {name}Value.Value;");
    }

    private static void FrameHelpers(CodeWriter code, bool clientStreams)
    {
        foreach (var line in ValueWalk.Split('\n'))
        {
            code.Line(line.TrimEnd('\r'));
        }

        code.Open(
            $"private static async {Tasks}.ValueTask<byte[]?> DrainUnaryAsync({S}.OperationCall operation, bool expectMessage, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line("byte[]? payload = null;");
        code.Open("while (true)");
        code.Line(
            "var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (raw.Length == 0)");
        code.Open("if (operation.Stream.PeerReset is not null)");
        code.Line("return null;");
        code.Close();
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(raw.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
        code.Open($"if (raw.Span[0] == (byte){S}.FrameType.Message)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("return null;");
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("return null;");
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != raw.Length)"
        );
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Open("if (expectMessage && payload is null)");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Line("return payload ?? [];");
        code.Close();
        code.Open(
            $"if (frame.Type != {S}.FrameType.Message || !expectMessage || payload is not null)"
        );
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return null;");
        code.Close();
        code.Open(
            "if (!operation.TryRetain((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span))))"
        );
        code.Line("return null;");
        code.Close();
        code.Line("payload = frame.Payload.ToArray();");
        code.Close();
        code.Close();

        if (clientStreams)
        {
            code.Line(
                $"private delegate {Ser}.WireReason ReadMessage<T>({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out T value);"
            );
            code.Open(
                $"private static async {Tasks}.ValueTask<bool> DrainMessagesAsync<T>({S}.OperationCall operation, {Coll}.List<T> messages, ReadMessage<T> read, {Threading}.CancellationToken cancellationToken)"
            );
            code.Open("while (true)");
            code.Line(
                "var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
            );
            code.Open("if (raw.Length == 0)");
            code.Open("if (operation.Stream.PeerReset is not null)");
            code.Line("return false;");
            code.Close();
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Line(
                $"var reason = {S}.FrameCodec.TryRead(raw.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
            );
            code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
            code.Open($"if (raw.Span[0] == (byte){S}.FrameType.Message)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("return false;");
            code.Close();
            code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
            code.Line("return false;");
            code.Close();
            code.Open(
                $"if (reason != {S}.FrameReason.None || frame is null || consumed != raw.Length)"
            );
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Open($"if (frame.Type == {S}.FrameType.End)");
            code.Line("return true;");
            code.Close();
            code.Open($"if (frame.Type != {S}.FrameType.Message)");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Open(
                "if (!operation.TryRetain((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span))))"
            );
            code.Line("return false;");
            code.Close();
            code.Line("var judged = read(operation.Codec, frame.Payload.Span, out var item);");
            code.Open($"if (judged != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(judged)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return false;");
            code.Close();
            code.Line("messages.Add(item);");
            code.Close();
            code.Close();
            code.Open(
                $"private static async {Coll}.IAsyncEnumerable<T> Enumerate<T>({Coll}.IReadOnlyList<T> items)"
            );
            code.Line($"await {Tasks}.Task.CompletedTask.ConfigureAwait(false);");
            code.Open("foreach (var item in items)");
            code.Line("yield return item;");
            code.Close();
            code.Close();
        }

        code.Open(
            $"private static async {Tasks}.ValueTask WriteApplicationProblemAsync({S}.OperationCall operation, {S}.Problem problem, {Threading}.CancellationToken cancellationToken)"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Open($"foreach (var allowed in operation.Operation.Problems)");
        code.Open("if (allowed == problem.Status)");
        code.Line(
            "await operation.WriteProblemAsync(problem, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        code.Close();
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.InternalError, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open(
            $"private static async {Tasks}.ValueTask WriteUnhandledAsync({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.InternalError, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
    }

    private const string ValueWalk = """
private static long CountValues(global::OpenTransport.Session.SessionCodecKind codec, global::System.ReadOnlySpan<byte> payload) =>
    codec == global::OpenTransport.Session.SessionCodecKind.MessagePack ? CountMessagePackValues(payload) : CountJsonValues(payload);

private static long CountMessagePackValues(global::System.ReadOnlySpan<byte> payload)
{
    long count = 0;
    long remaining = 1;
    long position = 0;
    while (remaining > 0 && position < payload.Length)
    {
        var b = payload[(int)position];
        if (b == 0xc1)
        {
            break;
        }

        count++;
        remaining--;
        var (header, data, children) = WalkDescribe(payload, (int)position);
        if (header < 0 || position + header + data > payload.Length)
        {
            break;
        }

        position += header + data;
        remaining += children;
    }

    return count;
}

private static (int Header, long Data, long Children) WalkDescribe(global::System.ReadOnlySpan<byte> p, int at)
{
    var b = p[at];
    if (b is <= 0x7f or >= 0xe0)
    {
        return (1, 0, 0);
    }

    if (b <= 0x8f)
    {
        return (1, 0, 2L * (b & 0x0f));
    }

    if (b <= 0x9f)
    {
        return (1, 0, b & 0x0f);
    }

    if (b <= 0xbf)
    {
        return (1, b & 0x1f, 0);
    }

    return b switch
    {
        0xc0 or 0xc2 or 0xc3 => (1, 0, 0),
        0xc4 or 0xd9 => WalkWithLength(p, at, 1, 2, 1, 0),
        0xc5 or 0xda => WalkWithLength(p, at, 2, 3, 1, 0),
        0xc6 or 0xdb => WalkWithLength(p, at, 4, 5, 1, 0),
        0xc7 => WalkWithLength(p, at, 1, 3, 1, 0),
        0xc8 => WalkWithLength(p, at, 2, 4, 1, 0),
        0xc9 => WalkWithLength(p, at, 4, 6, 1, 0),
        0xca => (1, 4, 0),
        0xcb => (1, 8, 0),
        0xcc or 0xd0 => (1, 1, 0),
        0xcd or 0xd1 => (1, 2, 0),
        0xce or 0xd2 => (1, 4, 0),
        0xcf or 0xd3 => (1, 8, 0),
        0xd4 => (2, 1, 0),
        0xd5 => (2, 2, 0),
        0xd6 => (2, 4, 0),
        0xd7 => (2, 8, 0),
        0xd8 => (2, 16, 0),
        0xdc => WalkWithLength(p, at, 2, 3, 0, 1),
        0xdd => WalkWithLength(p, at, 4, 5, 0, 1),
        0xde => WalkWithLength(p, at, 2, 3, 0, 2),
        _ => WalkWithLength(p, at, 4, 5, 0, 2),
    };
}

private static (int Header, long Data, long Children) WalkWithLength(
    global::System.ReadOnlySpan<byte> p,
    int at,
    int width,
    int header,
    long dataFactor,
    long childFactor
)
{
    if (at + 1 + width > p.Length)
    {
        return (-1, 0, 0);
    }

    long n = 0;
    for (var i = 0; i < width; i++)
    {
        n = (n << 8) | p[at + 1 + i];
    }

    return (header, dataFactor * n, childFactor * n);
}

private static long CountJsonValues(global::System.ReadOnlySpan<byte> payload)
{
    long count = 0;
    var depth = 0L;
    var i = 0;
    while (i < payload.Length)
    {
        var b = payload[i];
        if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)',' or (byte)':')
        {
            i++;
            continue;
        }

        if (b is (byte)'[' or (byte)'{')
        {
            count++;
            depth++;
            i++;
            continue;
        }

        if (b is (byte)']' or (byte)'}')
        {
            if (depth == 0)
            {
                break;
            }

            depth--;
            i++;
            if (depth == 0)
            {
                break;
            }

            continue;
        }

        if (b == (byte)'"')
        {
            count++;
            i++;
            while (i < payload.Length && payload[i] != (byte)'"')
            {
                i += payload[i] == (byte)'\\' ? 2 : 1;
            }

            i++;
            if (depth == 0)
            {
                break;
            }

            continue;
        }

        if (b is (byte)'-' or (byte)'t' or (byte)'f' or (byte)'n' or (>= (byte)'0' and <= (byte)'9'))
        {
            count++;
            while (i < payload.Length && !WalkIsDelimiter(payload[i]))
            {
                i++;
            }

            if (depth == 0)
            {
                break;
            }

            continue;
        }

        break;
    }

    return count;
}

private static bool WalkIsDelimiter(byte b) =>
    b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)',' or (byte)']' or (byte)'}' or (byte)':';
""";
}
