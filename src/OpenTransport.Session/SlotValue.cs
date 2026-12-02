using System;
using System.Diagnostics.CodeAnalysis;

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
}
