// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;

namespace OpenTransport.Serialization.Generator.Tests;

/// <summary>Contract sources for the catalog tests, with every usual using in front of them.</summary>
internal static class CatalogSamples
{
    /// <summary>
    /// A contract of every kind and shape the catalog has: the 27 kinds, nullable, lists and maps (string and uuid keys), enums
    /// of every underlying kind and flags, a union with its own members and an abstract level between it and a case, a
    /// generic template, a template with a generic abstract base, recursion, a template of two parameters, descriptions, and
    /// two closed uses that only a <c>[WireRoots]</c> method names.
    /// </summary>
    internal const string KITCHEN_SINK = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.Numerics;
        using System.Runtime.Serialization;
        using OpenTransport.Serialization;

        namespace Acme.Sink;

        /// <summary>Every kind of the slot table.</summary>
        [DataContract]
        [Description("Every kind of the slot table: <b>27</b> of them, \"quoted\" & escaped.")]
        internal sealed record Everything
        {
            [DataMember] public required bool BooleanValue { get; init; }
            [DataMember] public required sbyte Int8Value { get; init; }
            [DataMember] public required short Int16Value { get; init; }
            [DataMember] public required int Int32Value { get; init; }
            [DataMember] public required long Int64Value { get; init; }
            [DataMember] public required Int128 Int128Value { get; init; }
            [DataMember] public required byte Uint8Value { get; init; }
            [DataMember] public required ushort Uint16Value { get; init; }
            [DataMember] public required uint Uint32Value { get; init; }
            [DataMember] public required ulong Uint64Value { get; init; }
            [DataMember] public required UInt128 Uint128Value { get; init; }
            [DataMember] public required Half Binary16Value { get; init; }
            [DataMember] public required float Binary32Value { get; init; }
            [DataMember] public required double Binary64Value { get; init; }
            [DataMember] public required Binary128 Binary128Value { get; init; }
            [DataMember] public required Decimal32 Decimal32Value { get; init; }
            [DataMember] public required Decimal64 Decimal64Value { get; init; }
            [DataMember] public required Decimal128 Decimal128Value { get; init; }
            [DataMember] public required string StringValue { get; init; }
            [DataMember] public required byte[] BytesValue { get; init; }
            [DataMember] public required Guid UuidValue { get; init; }
            [DataMember] public required Uri UriValue { get; init; }
            [DataMember] public required DateTimeOffset DatetimeValue { get; init; }
            [DataMember] public required DateOnly DateValue { get; init; }
            [DataMember] public required TimeOnly TimeValue { get; init; }
            [DataMember] public required TimeSpan DurationValue { get; init; }
            [DataMember] public required JsonNode JsonValue { get; init; }
            [DataMember] public Decimal128? NullableDecimal { get; init; }
            [DataMember] public required IReadOnlyList<JsonNode> JsonList { get; init; }
            [DataMember] public required IReadOnlyList<Uri> UriList { get; init; }
        }

        [DataContract]
        [Description("First line.\nSecond line\twith a tab and \"\"\"three quotes\"\"\".")]
        internal sealed record Containers
        {
            [DataMember] public required IReadOnlyList<IReadOnlyList<int>> Grid { get; init; }
            [DataMember] public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, long>> Nested { get; init; }
            [DataMember] public required IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> TagsById { get; init; }
            [DataMember] public IReadOnlyDictionary<string, string>? MaybeLabels { get; init; }
            [DataMember] public required IReadOnlyDictionary<string, JsonNode> Payload { get; init; }
            [DataMember] public required IReadOnlyDictionary<string, byte[]> Blobs { get; init; }
            [DataMember] public required IReadOnlyCollection<int?> Items { get; init; }
        }

        [DataContract] internal enum Level8 : sbyte { [EnumMember] Low = -1, [EnumMember] Normal = 0, [EnumMember] High = 5 }
        [DataContract] internal enum Level16 : short { [EnumMember] Low = -300, [EnumMember] High = 300 }
        [DataContract] internal enum Level32 : int { [EnumMember] Low = int.MinValue, [EnumMember] High = int.MaxValue }
        [DataContract] internal enum Level64 : long { [EnumMember] Low = 9007199254740992, [EnumMember] High = 9007199254740993 }
        [DataContract] internal enum Code8 : byte { [EnumMember] Zero = 0, [EnumMember] Max = 255 }
        [DataContract] internal enum Code16 : ushort { [EnumMember] Zero = 0, [EnumMember] Max = 65535 }
        [DataContract] internal enum Code32 : uint { [EnumMember] Zero = 0, [EnumMember] Max = 4294967295 }
        [DataContract] internal enum Code64 : ulong { [EnumMember] Zero = 0, [EnumMember] High = 9223372036854775808, [EnumMember] Max = 18446744073709551615 }

        /// <summary>A flags type.</summary>
        [DataContract]
        [Flags]
        [Description("What a user may do.")]
        internal enum Rights : byte
        {
            [EnumMember] None = 0,
            [EnumMember] [Description("May read.")] Read = 1,
            [EnumMember] Write = 2,
            [EnumMember] Execute = 4,
        }

        /// <summary>A union with its own level of members; a case reaches it through an abstract level.</summary>
        [DataContract]
        [Description("Something that happened.")]
        [KnownType(typeof(Started))]
        [KnownType(typeof(Stopped))]
        [KnownType(typeof(Noted))]
        internal abstract record Event
        {
            [DataMember(Order = 0)] public required Guid Source { get; init; }
            [DataMember] public required DateTimeOffset At { get; init; }
        }

        [DataContract] internal sealed record Started : Event { [DataMember] public required string Plan { get; init; } }
        [DataContract] internal sealed record Stopped : Event { [DataMember] public string? Reason { get; init; } }

        [DataContract]
        internal abstract record Audited : Event
        {
            [DataMember] public required string By { get; init; }
        }

        [DataContract] internal sealed record Noted : Audited { [DataMember] public required string Text { get; init; } }

        /// <summary>A union without members of its own.</summary>
        [DataContract]
        [KnownType(typeof(Circle))]
        [KnownType(typeof(Square))]
        internal abstract record Shape;

        [DataContract] internal sealed record Circle : Shape { [DataMember] public required int Radius { get; init; } [DataMember] public string? Label { get; init; } }
        [DataContract] internal sealed record Square : Shape { [DataMember] public required int Side { get; init; } }

        /// <summary>A generic template.</summary>
        [DataContract]
        [Description("One page of T.")]
        internal sealed record Page<T>
        {
            [DataMember] public required IReadOnlyList<T> Items { get; init; }
            [DataMember] public string? Next { get; init; }
            [DataMember] public required int Total { get; init; }
        }

        /// <summary>A generic abstract base and a concrete type that closes it.</summary>
        [DataContract]
        internal abstract record Envelope<T>
        {
            [DataMember] public required T Payload { get; init; }
        }

        [DataContract] internal sealed record Letter : Envelope<string> { [DataMember] public required string Subject { get; init; } }

        /// <summary>Regular recursion: a template that names itself with its own parameter.</summary>
        [DataContract]
        internal sealed record Chain<T>
        {
            [DataMember] public Chain<T>? Next { get; init; }
            [DataMember] public required T Value { get; init; }
        }

        [DataContract]
        internal sealed record Pair<K, V>
        {
            [DataMember] public required K First { get; init; }
            [DataMember] public required V Second { get; init; }
        }

        [DataContract]
        internal sealed record Box
        {
            [DataMember] public Page<Everything>? MaybeValue { get; init; }
            [DataMember] public required Page<int> Numbers { get; init; }
            [DataMember] public required IReadOnlyList<Pair<string, int?>> Pairs { get; init; }
            [DataMember] public required Page<Rights> Rights { get; init; }
            [DataMember] public Event? Last { get; init; }
            [DataMember] public required IReadOnlyDictionary<string, Shape> Shapes { get; init; }
            [DataMember] public required Chain<Level8> Chain { get; init; }
        }

        /// <summary>Two closed uses that no member names; a codec is asked for them.</summary>
        internal abstract class Roots
        {
            [global::OpenTransport.Serialization.Generated.WireRoots]
            public abstract void Of(Chain<string> chain, Pair<string, Guid> pair, Letter letter);
        }
        """;

    /// <summary>
    /// The C# mirror of <c>conformance/catalog/client-defaults.catalog.json</c>: every eligible slot, including
    /// <c>Draft.literal</c>, a positional record default, and the union the fixture keeps so a case cannot carry a default.
    /// </summary>
    internal const string CLIENT_DEFAULTS = """
        using System;
        using System.Numerics;
        using System.Runtime.Serialization;
        using OpenTransport.Serialization;

        namespace Acme.Defaults;

        [DataContract]
        internal enum Color
        {
            [EnumMember]
            Red = 0,

            [EnumMember]
            Blue = 1,
        }

        [DataContract]
        internal sealed record Draft
        {
            [DataMember, ClientDefault]
            public required bool Active { get; init; } = false;

            [DataMember, ClientDefault]
            public required string Blank { get; init; } = "";

            [DataMember, ClientDefault]
            public int? Count { get; init; } = 4;

            [DataMember, ClientDefault]
            public required Color Hue { get; init; } = Color.Blue;

            [DataMember, ClientDefault]
            public required string Label { get; init; } = "none";

            [DataMember, ClientDefault]
            public required int Level { get; init; } = 7;

            [DataMember, ClientDefault]
            public required string Literal { get; init; } = "say \"hi\" \\ $ {x} café";

            [DataMember, ClientDefault]
            public string? Note { get; init; } = null;

            [DataMember, ClientDefault]
            public required Int128 Wide { get; init; } = 0;
        }

        [DataContract]
        internal sealed record Filter([property: DataMember, ClientDefault] bool Include = true);

        [DataContract]
        internal sealed record Query
        {
            [DataMember]
            public required Filter Filter { get; init; }
        }

        [DataContract]
        internal sealed record Ack;

        [DataContract]
        [KnownType(typeof(Picked))]
        [KnownType(typeof(Side))]
        internal abstract record Choice
        {
            [DataMember]
            public required bool Flag { get; init; }
        }

        [DataContract]
        internal sealed record Picked : Choice;

        [DataContract]
        internal sealed record Side : Choice
        {
            [DataMember]
            public required bool Extra { get; init; }
        }

        [DataContract]
        internal sealed record Survey
        {
            [DataMember(Order = 0)]
            public required Guid Id { get; init; }

            [DataMember]
            public required string Title { get; init; }
        }

        [DataContract]
        internal sealed record SurveyPatch
        {
            [DataMember, ClientDefault]
            public required string Note { get; init; } = "keep";
        }
        """;

    /// <summary>
    /// Contracts a person could plausibly write that are not the kitchen sink. Each one either gives a catalog that
    /// <c>tools/CatalogCheck</c> and the strict reader accept, or an <c>OTS</c> error and no catalog; none gives an invalid
    /// catalog or an internal error.
    /// </summary>
    internal static IEnumerable<(string Name, string Source)> Plausible()
    {
        const string USINGS =
            "using System;\nusing System.Collections.Generic;\nusing System.Runtime.Serialization;\nusing OpenTransport.Serialization;\n";
        (string, string) Sample(string name, string body) =>
            (name, CatalogDiagnosticCases.InNamespace(USINGS, body));
        yield return Sample(
            "a template with a parameter that no member uses",
            """
            [DataContract] internal sealed record Phantom<T> { [DataMember] public required int Count { get; init; } }
            [DataContract] internal sealed record Holder { [DataMember] public required Phantom<string> P { get; init; } }
            """
        );
        yield return Sample(
            "a template that derives from a generic base with its own parameter",
            """
            [DataContract] internal abstract record Base<T> { [DataMember] public required T Payload { get; init; } }
            [DataContract] internal sealed record Child<T> : Base<T> { [DataMember] public required int Extra { get; init; } }
            [DataContract] internal sealed record Holder { [DataMember] public required Child<int> C { get; init; } [DataMember] public required Child<string> D { get; init; } }
            """
        );
        yield return Sample(
            "types nested in types that are not generic",
            """
            internal static class Outer { [DataContract] public sealed record Inner { [DataMember] public required int Value { get; init; } } [DataContract] public enum E { [EnumMember] A = 0 } }
            [DataContract] internal sealed record Holder { [DataMember] public required Outer.Inner Item { get; init; } [DataMember] public required Outer.E Kind { get; init; } }
            """
        );
        yield return Sample(
            "a generic nested in a type that is not generic",
            """
            internal static class Outer { [DataContract] public sealed record Page<T> { [DataMember] public required IReadOnlyList<T> Items { get; init; } } }
            [DataContract] internal sealed record Holder { [DataMember] public required Outer.Page<int> P { get; init; } }
            """
        );
        yield return Sample(
            "a template with nullable arguments and a nullable member",
            """
            [DataContract] internal sealed record Box<T> { [DataMember] public required T Content { get; init; } }
            [DataContract] internal sealed record Holder { [DataMember] public required Box<int?> A { get; init; } [DataMember] public Box<string?>? B { get; init; } }
            """
        );
        yield return Sample(
            "a template whose arguments are unions, enums and other templates",
            """
            [DataContract] internal sealed record Box<T> { [DataMember] public required T Content { get; init; } }
            [DataContract] internal enum E { [EnumMember] A = 0 }
            [DataContract] [KnownType(typeof(C))] internal abstract record U;
            [DataContract] internal sealed record C : U { [DataMember] public required int X { get; init; } }
            [DataContract] internal sealed record Holder { [DataMember] public required Box<U> A { get; init; } [DataMember] public required Box<E> B { get; init; } [DataMember] public required Box<Box<int>> C { get; init; } }
            """
        );
        yield return Sample(
            "maps keyed by string and by uuid whose values are templates",
            """
            [DataContract] internal sealed record Box<T> { [DataMember] public required T Content { get; init; } }
            [DataContract] internal sealed record Holder { [DataMember] public required IReadOnlyDictionary<Guid, Box<int>> A { get; init; } [DataMember] public required IReadOnlyDictionary<string, Box<string>> B { get; init; } }
            """
        );
        yield return Sample(
            "an empty record, an empty template and a record of a nullable list",
            """
            [DataContract] internal sealed record Empty;
            [DataContract] internal sealed record EmptyOf<T>;
            [DataContract] internal sealed record Holder { [DataMember] public required EmptyOf<int> E { get; init; } [DataMember] public IReadOnlyList<Empty>? Many { get; init; } }
            """
        );
        yield return Sample(
            "enums of every underlying kind inside a union case",
            """
            [DataContract] internal enum B8 : byte { [EnumMember] A = 255 }
            [DataContract] internal enum S8 : sbyte { [EnumMember] A = -128 }
            [DataContract] internal enum U64 : ulong { [EnumMember] A = 18446744073709551615 }
            [DataContract] [KnownType(typeof(C))] internal abstract record U;
            [DataContract] internal sealed record C : U { [DataMember] public required B8 A { get; init; } [DataMember] public required S8 B { get; init; } [DataMember] public required U64 D { get; init; } }
            """
        );
        yield return Sample(
            "members that differ only in the case of the first letter of their type names",
            """
            [DataContract] internal sealed record Alpha { [DataMember] public required int X { get; init; } }
            [DataContract] internal sealed record Beta { [DataMember] public required Alpha Alpha { get; init; } [DataMember] public required int AlphaCount { get; init; } }
            """
        );
        yield return Sample(
            "a union whose cases share an abstract level and a generic base",
            """
            [DataContract] [KnownType(typeof(A))] [KnownType(typeof(B))] internal abstract record U { [DataMember] public required int Id { get; init; } }
            [DataContract] internal abstract record Mid<T> : U { [DataMember] public required T Value { get; init; } }
            [DataContract] internal sealed record A : Mid<int>;
            [DataContract] internal sealed record B : Mid<string> { [DataMember] public required int Extra { get; init; } }
            """
        );
    }
}
