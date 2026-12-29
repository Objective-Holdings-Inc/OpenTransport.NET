// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>The name lists of <c>catalog.md</c> sections 10 (OT-CAT-091 to 093).</summary>
internal static class ReservedNames
{
    /// <summary>The name of the type the generator writes for the roots of <c>closedUses</c>; a catalog type of that name would collide with it.</summary>
    public const string CLOSED_USE_ROOTS = "ClosedUseRoots";

    /// <summary>Names that shadow a core type of C# or Dart in generated code (OT-CAT-091).</summary>
    public static readonly IReadOnlySet<string> CoreTypeNames = new HashSet<string>(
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
    public static readonly IReadOnlySet<string> DartReservedWords = new HashSet<string>(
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
    public static readonly IReadOnlySet<string> DartBuiltInTypeNames = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "Function",
    };

    /// <summary>Members that C# and Dart define on every object or record, as wire names (OT-CAT-092).</summary>
    public static readonly IReadOnlySet<string> ReservedMemberNames = new HashSet<string>(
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
    public static readonly IReadOnlySet<string> ReservedEnumMemberNames = new HashSet<string>(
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

    /// <summary>The keywords of C# (the language reference, "C# keywords").</summary>
    public static readonly IReadOnlySet<string> CSharpKeywords = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "abstract",
        "as",
        "base",
        "bool",
        "break",
        "byte",
        "case",
        "catch",
        "char",
        "checked",
        "class",
        "const",
        "continue",
        "decimal",
        "default",
        "delegate",
        "do",
        "double",
        "else",
        "enum",
        "event",
        "explicit",
        "extern",
        "false",
        "finally",
        "fixed",
        "float",
        "for",
        "foreach",
        "goto",
        "if",
        "implicit",
        "in",
        "int",
        "interface",
        "internal",
        "is",
        "lock",
        "long",
        "namespace",
        "new",
        "null",
        "object",
        "operator",
        "out",
        "override",
        "params",
        "private",
        "protected",
        "public",
        "readonly",
        "ref",
        "return",
        "sbyte",
        "sealed",
        "short",
        "sizeof",
        "stackalloc",
        "static",
        "string",
        "struct",
        "switch",
        "this",
        "throw",
        "true",
        "try",
        "typeof",
        "uint",
        "ulong",
        "unchecked",
        "unsafe",
        "ushort",
        "using",
        "virtual",
        "void",
        "volatile",
        "while",
    };

    /// <summary>Keywords that Roslyn reads and the C# language reference does not list: a namespace segment of one does not compile.</summary>
    public static readonly IReadOnlySet<string> CSharpInternalKeywords = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "__arglist",
        "__makeref",
        "__reftype",
        "__refvalue",
    };

    /// <summary>Names a Windows file system treats as a device, in capitals, with or without an extension.</summary>
    public static readonly IReadOnlySet<string> DeviceNames = new HashSet<string>(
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

    /// <summary>
    /// The core types of Dart written in lower case: a member of one of these names hides the type inside its class and Dart has
    /// no escape (OT-CAT-093).
    /// </summary>
    public static readonly IReadOnlySet<string> DartCoreTypeIdentifiers = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "bool",
        "double",
        "dynamic",
        "int",
        "num",
    };
}
