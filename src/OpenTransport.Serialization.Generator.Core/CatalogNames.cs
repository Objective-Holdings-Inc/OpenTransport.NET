// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// The name lists of <c>catalog.md</c> section 10 (OT-CAT-091 to 094), written into Core because the generator runs in the
/// compiler (netstandard2.0). The reader of the C# contract-type generator holds the same lists; a test fails when they differ.
/// </summary>
internal static class CatalogNames
{
    /// <summary>Names that shadow a core type of C# or Dart in generated code (OT-CAT-091, 094).</summary>
    internal static readonly HashSet<string> CoreTypeNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "System",
        "Numerics",
        "OpenTransport",
        "Serialization",
        "Int128",
        "UInt128",
        "Uint64",
        "Uint128",
        "Half",
        "Binary128",
        "Float16",
        "Float32",
        "Float128",
        "Decimal32",
        "Decimal64",
        "Decimal128",
        "Guid",
        "UuidValue",
        "DateTimeOffset",
        "DateOnly",
        "TimeOnly",
        "TimeSpan",
        "OffsetDateTime",
        "LocalDate",
        "LocalTime",
        "Duration",
        "String",
        "Uint8List",
        "Flags",
        "IReadOnlyList",
        "IReadOnlyDictionary",
        "List",
        "Map",
        "DataContract",
        "KnownType",
        "JsonNode",
        "JsonValue",
        "DataMember",
        "EnumMember",
        "IReadOnlyCollection",
        "IReadOnlySet",
        "MappableClass",
        "MappableEnum",
        "MappableValue",
        "MappableField",
        "OtWriter",
        "OtReader",
        "Set",
        "Dictionary",
        "Array",
        "Object",
        "Uuid",
        "Int",
        "Integer",
        "Double",
        "Bool",
        "Boolean",
        "Dynamic",
        "Void",
        "Type",
        "Enum",
        "Exception",
        "Error",
        "Task",
        "Stream",
        "Future",
        "Iterable",
        "DateTime",
        "Decimal",
        "Uri",
        "Nullable",
        "Null",
        "Never",
        "ArgumentError",
        "BigInt",
        "Comparable",
        "FormatException",
        "Iterator",
        "Pattern",
        "RangeError",
        "Record",
        "StackTrace",
        "StateError",
        "Symbol",
        "TypeError",
        "UnsupportedError",
        "Byte",
        "Char",
        "Int16",
        "Int32",
        "Int64",
        "IntPtr",
        "SByte",
        "Single",
        "UInt16",
        "UInt32",
        "UInt64",
        "UIntPtr",
    };

    /// <summary>The reserved words of Dart plus <c>await</c> and <c>yield</c> (OT-CAT-093).</summary>
    internal static readonly HashSet<string> DartReservedWords = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "assert",
        "await",
        "break",
        "case",
        "catch",
        "class",
        "const",
        "continue",
        "default",
        "do",
        "else",
        "enum",
        "extends",
        "false",
        "final",
        "finally",
        "for",
        "if",
        "in",
        "is",
        "new",
        "null",
        "rethrow",
        "return",
        "super",
        "switch",
        "this",
        "throw",
        "true",
        "try",
        "var",
        "void",
        "while",
        "with",
        "yield",
    };

    /// <summary>The built-in identifiers of Dart written with a capital: a type cannot be declared with one.</summary>
    internal static readonly HashSet<string> DartBuiltInTypeNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "Function",
    };

    /// <summary>Members that C# and Dart define on every object or record, as wire names (OT-CAT-092).</summary>
    internal static readonly HashSet<string> ReservedMemberNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "equals",
        "getHashCode",
        "toString",
        "getType",
        "referenceEquals",
        "memberwiseClone",
        "finalize",
        "equalityContract",
        "deconstruct",
        "printMembers",
        "hashCode",
        "runtimeType",
        "noSuchMethod",
        "copyWith",
        "identical",
        "print",
    };

    /// <summary>The members a Dart <c>enum</c> defines itself (OT-CAT-092), with the first letter lowered.</summary>
    internal static readonly HashSet<string> ReservedEnumMemberNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "values",
        "index",
        "name",
        "hashCode",
        "toString",
        "runtimeType",
        "noSuchMethod",
    };

    /// <summary>
    /// The core types of Dart written in lower case: a member of one of these names hides the type inside its class and Dart has
    /// no escape (OT-CAT-093).
    /// </summary>
    internal static readonly HashSet<string> DartCoreTypeIdentifiers = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "bool",
        "double",
        "dynamic",
        "int",
        "num",
    };

    /// <summary>The name of the type the C# contract-type generator writes for the roots of <c>closedUses</c>; a catalog type of that name would collide with it.</summary>
    internal const string CLOSED_USE_ROOTS = "ClosedUseRoots";

    /// <summary>Names a Windows file system treats as a device, in capitals, with or without an extension.</summary>
    internal static readonly HashSet<string> DeviceNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "CON",
        "PRN",
        "AUX",
        "NUL",
        "COM1",
        "COM2",
        "COM3",
        "COM4",
        "COM5",
        "COM6",
        "COM7",
        "COM8",
        "COM9",
        "LPT1",
        "LPT2",
        "LPT3",
        "LPT4",
        "LPT5",
        "LPT6",
        "LPT7",
        "LPT8",
        "LPT9",
    };
}
