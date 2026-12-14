// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace OpenTransport.Session;

/// <summary>One parameter value of an <c>OPEN</c>, immutable.</summary>
[SuppressMessage(
    "Design",
    "CA1034:Nested types should not be visible",
    Justification = "A closed hierarchy of immutable slot values; each kind is a nested type."
)]
public abstract class SlotValue
{
    private SlotValue() { }

    /// <summary>A uuid.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UuidValue : SlotValue
    {
        /// <summary>Builds a uuid value.</summary>
        /// <param name="value">The uuid.</param>
        public UuidValue(Guid value) => Value = value;

        /// <summary>The uuid.</summary>
        public Guid Value { get; }
    }

    /// <summary>A null of a nullable slot.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class NullValue : SlotValue
    {
        /// <summary>The single null value.</summary>
        public static NullValue Instance { get; } = new();

        private NullValue() { }
    }

    /// <summary>An int32.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class Int32Value : SlotValue
    {
        /// <summary>Builds an int32 value.</summary>
        /// <param name="value">The integer.</param>
        public Int32Value(int value) => Value = value;

        /// <summary>The integer.</summary>
        public int Value { get; }
    }

    /// <summary>A date.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class DateValue : SlotValue
    {
        /// <summary>Builds a date value.</summary>
        /// <param name="value">The date.</param>
        public DateValue(DateOnly value) => Value = value;

        /// <summary>The date.</summary>
        public DateOnly Value { get; }
    }

    /// <summary>A string.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class StringValue : SlotValue
    {
        /// <summary>Builds a string value.</summary>
        /// <param name="value">The string.</param>
        public StringValue(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Value = value;
        }

        /// <summary>The string.</summary>
        public string Value { get; }
    }

    /// <summary>A boolean.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class BooleanValue : SlotValue
    {
        /// <summary>Builds a boolean value.</summary>
        /// <param name="value">The boolean.</param>
        public BooleanValue(bool value) => Value = value;

        /// <summary>The boolean.</summary>
        public bool Value { get; }
    }

    /// <summary>An int8.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class Int8Value : SlotValue
    {
        /// <summary>Builds an int8 value.</summary>
        /// <param name="value">The integer.</param>
        public Int8Value(sbyte value) => Value = value;

        /// <summary>The integer.</summary>
        public sbyte Value { get; }
    }

    /// <summary>An int16.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class Int16Value : SlotValue
    {
        /// <summary>Builds an int16 value.</summary>
        /// <param name="value">The integer.</param>
        public Int16Value(short value) => Value = value;

        /// <summary>The integer.</summary>
        public short Value { get; }
    }

    /// <summary>An int64.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class Int64Value : SlotValue
    {
        /// <summary>Builds an int64 value.</summary>
        /// <param name="value">The integer.</param>
        public Int64Value(long value) => Value = value;

        /// <summary>The integer.</summary>
        public long Value { get; }
    }

    /// <summary>An int128.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class Int128Value : SlotValue
    {
        /// <summary>Builds an int128 value.</summary>
        /// <param name="value">The integer.</param>
        public Int128Value(Int128 value) => Value = value;

        /// <summary>The integer.</summary>
        public Int128 Value { get; }
    }

    /// <summary>A uint8.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UInt8Value : SlotValue
    {
        /// <summary>Builds a uint8 value.</summary>
        /// <param name="value">The integer.</param>
        public UInt8Value(byte value) => Value = value;

        /// <summary>The integer.</summary>
        public byte Value { get; }
    }

    /// <summary>A uint16.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UInt16Value : SlotValue
    {
        /// <summary>Builds a uint16 value.</summary>
        /// <param name="value">The integer.</param>
        public UInt16Value(ushort value) => Value = value;

        /// <summary>The integer.</summary>
        public ushort Value { get; }
    }

    /// <summary>A uint32.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UInt32Value : SlotValue
    {
        /// <summary>Builds a uint32 value.</summary>
        /// <param name="value">The integer.</param>
        public UInt32Value(uint value) => Value = value;

        /// <summary>The integer.</summary>
        public uint Value { get; }
    }

    /// <summary>A uint64.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UInt64Value : SlotValue
    {
        /// <summary>Builds a uint64 value.</summary>
        /// <param name="value">The integer.</param>
        public UInt64Value(ulong value) => Value = value;

        /// <summary>The integer.</summary>
        public ulong Value { get; }
    }

    /// <summary>A uint128.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class UInt128Value : SlotValue
    {
        /// <summary>Builds a uint128 value.</summary>
        /// <param name="value">The integer.</param>
        public UInt128Value(UInt128 value) => Value = value;

        /// <summary>The integer.</summary>
        public UInt128 Value { get; }
    }

    /// <summary>A time of day.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class TimeValue : SlotValue
    {
        /// <summary>Builds a time value.</summary>
        /// <param name="value">The time.</param>
        public TimeValue(TimeOnly value) => Value = value;

        /// <summary>The time.</summary>
        public TimeOnly Value { get; }
    }

    /// <summary>A date and time with offset.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "Closed hierarchy of immutable slot values."
    )]
    public sealed class DateTimeValue : SlotValue
    {
        /// <summary>Builds a datetime value.</summary>
        /// <param name="value">The date and time.</param>
        public DateTimeValue(DateTimeOffset value) => Value = value;

        /// <summary>The date and time.</summary>
        public DateTimeOffset Value { get; }
    }
}
