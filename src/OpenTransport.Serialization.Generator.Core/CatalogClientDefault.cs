// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenTransport.Serialization.Generator;

/// <summary>
/// OT-CAT-110: a <c>[ClientDefault]</c> marker is the catalog key <c>clientDefault</c>. The constant is the member's
/// initializer, read from Roslyn symbols and syntax, never by reflection. Reachability (OT-CAT-111) is CatalogCheck's job.
/// </summary>
internal static class CatalogClientDefault
{
    internal const string ATTRIBUTE = "OpenTransport.Serialization.ClientDefaultAttribute";

    private static readonly HashSet<string> IntegerKinds = new(StringComparer.Ordinal)
    {
        "int8",
        "int16",
        "int32",
        "int64",
        "int128",
        "uint8",
        "uint16",
        "uint32",
        "uint64",
        "uint128",
    };

    private static readonly Dictionary<string, (BigInteger Min, BigInteger Max)> Ranges = new(
        StringComparer.Ordinal
    )
    {
        ["int8"] = (sbyte.MinValue, sbyte.MaxValue),
        ["int16"] = (short.MinValue, short.MaxValue),
        ["int32"] = (int.MinValue, int.MaxValue),
        ["int64"] = (long.MinValue, long.MaxValue),
        ["int128"] = (-(BigInteger.One << 127), (BigInteger.One << 127) - 1),
        ["uint8"] = (0, byte.MaxValue),
        ["uint16"] = (0, ushort.MaxValue),
        ["uint32"] = (0, uint.MaxValue),
        ["uint64"] = (0, ulong.MaxValue),
        ["uint128"] = (0, (BigInteger.One << 128) - 1),
    };

    internal static bool HasMarker(IPropertySymbol property)
    {
        if (HasAttribute(property))
        {
            return true;
        }

        var parameter = MatchingParameter(property);
        return parameter is not null && HasAttribute(parameter);
    }

    /// <summary>
    /// The constant of a marked member. Sources are the property initializer, a field initializer on the same name,
    /// and every non-implicit constructor parameter of that name (the primary / positional parameter included).
    /// Declaration order and partial-file order do not choose a winner: equal constants agree, unequal constants are
    /// <see cref="ClientDefaultState.NotConstant"/> with a message that names every source.
    /// </summary>
    internal static (ClientDefaultState State, object? Value, string? Fault) Lookup(
        IPropertySymbol property,
        Compilation compilation
    )
    {
        var sources = Sources(property, compilation);
        if (sources.Count == 0)
        {
            return (ClientDefaultState.Missing, null, null);
        }

        if (sources.Any(s => !s.Constant))
        {
            return (ClientDefaultState.NotConstant, null, null);
        }

        var first = sources[0];
        for (var i = 1; i < sources.Count; i++)
        {
            if (!SameConstant(first.Value, sources[i].Value))
            {
                var labels = sources
                    .Select(s => s.Kind + " " + Format(s.Value))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(s => s, StringComparer.Ordinal);
                return (
                    ClientDefaultState.NotConstant,
                    null,
                    "'"
                        + property.ContainingType.Name
                        + "."
                        + property.Name
                        + "' has more than one constant default ("
                        + string.Join(", ", labels)
                        + ") (OT-CAT-110)"
                );
            }
        }

        return (ClientDefaultState.Constant, first.Value, null);
    }

    /// <summary>
    /// The JSON fragment of a marked member, or the catalog code and message when the marker is refused. A union or
    /// union-case member is refused by the caller before this runs.
    /// </summary>
    internal static bool TryWrite(
        TypeExpr type,
        IReadOnlyList<string> parameters,
        IReadOnlyDictionary<string, CatalogEnum> enums,
        ClientDefaultState state,
        object? value,
        string label,
        out string? json,
        out string code,
        out string message
    )
    {
        json = null;
        code = "";
        message = "";
        var slot = Classify(type, parameters, enums);
        if (slot is IneligibleSlot)
        {
            code = "client-default-ineligible";
            message =
                "'"
                + label
                + "' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)";
            return false;
        }

        if (state == ClientDefaultState.Missing)
        {
            code = "client-default-missing";
            message =
                "'"
                + label
                + "' is marked with [ClientDefault] and has no constant default (OT-CAT-110)";
            return false;
        }

        if (state == ClientDefaultState.NotConstant)
        {
            code = "client-default-not-constant";
            message =
                "'"
                + label
                + "' clientDefault is not a compile-time constant of the slot (OT-CAT-110)";
            return false;
        }

        var core = slot;
        var nullAllowed = false;
        if (slot is NullableSlot nullable)
        {
            nullAllowed = true;
            core = nullable.Inner;
        }

        if (value is null)
        {
            if (!nullAllowed)
            {
                code = "client-default-missing";
                message =
                    "'"
                    + label
                    + "' is marked with [ClientDefault] and the value is null, and the member is not nullable, so there is no constant default (OT-CAT-110)";
                return false;
            }

            json = "null";
            return true;
        }

        switch (core)
        {
            case BoolSlot:
                if (value is not bool flag)
                {
                    return Kind(label, Shape(value), "a boolean", out code, out message);
                }

                json = flag ? "true" : "false";
                return true;
            case IntSlot integer:
                if (!TryInteger(value, out var number))
                {
                    return Kind(
                        label,
                        Shape(value),
                        Article(integer.Kind) + " " + integer.Kind,
                        out code,
                        out message
                    );
                }

                if (!InRange(integer.Kind, number, label, out code, out message))
                {
                    return false;
                }

                json = number.ToString(CultureInfo.InvariantCulture);
                return true;
            case StringSlot:
                if (value is not string text)
                {
                    return Kind(label, Shape(value), "a string", out code, out message);
                }

                var fault = CatalogText.Fault(
                    text,
                    CatalogText.MAX_TITLE_LENGTH,
                    singleLine: true,
                    allowTab: false
                );
                if (fault is not null)
                {
                    code = "invalid-text";
                    message = "the clientDefault of '" + label + "' " + fault;
                    return false;
                }

                json = CatalogJson.Quote(text);
                return true;
            case EnumSlot enumerated:
                if (!TryInteger(value, out var enumValue))
                {
                    return Kind(
                        label,
                        Shape(value),
                        "an integer of " + enumerated.Decl.Name,
                        out code,
                        out message
                    );
                }

                if (!InRange(enumerated.Decl.Underlying, enumValue, label, out code, out message))
                {
                    return false;
                }

                var declared = enumerated.Decl.Members.Any(m =>
                    BigInteger.Parse(m.Value, CultureInfo.InvariantCulture) == enumValue
                );
                if (!declared)
                {
                    code = "client-default-undeclared";
                    message =
                        "'"
                        + label
                        + "' clientDefault "
                        + enumValue.ToString(CultureInfo.InvariantCulture)
                        + " is not a declared value of "
                        + enumerated.Decl.Name
                        + " (OT-CAT-110)";
                    return false;
                }

                json = enumValue.ToString(CultureInfo.InvariantCulture);
                return true;
            default:
                code = "client-default-ineligible";
                message =
                    "'"
                    + label
                    + "' is not a slot a client default can carry: clientDefault is a boolean, an integer, a plain enum integer, a string, or null of one of those, and not a flags member (OT-CAT-110)";
                return false;
        }
    }

    private static bool Kind(
        string label,
        string shape,
        string expected,
        out string code,
        out string message
    )
    {
        code = "client-default-kind";
        message =
            "'" + label + "' clientDefault is a " + shape + ", not " + expected + " (OT-CAT-110)";
        return false;
    }

    private static bool InRange(
        string kind,
        BigInteger value,
        string label,
        out string code,
        out string message
    )
    {
        var (min, max) = Ranges[kind];
        if (value < min || value > max)
        {
            code = "client-default-range";
            message =
                "'"
                + label
                + "' clientDefault "
                + value.ToString(CultureInfo.InvariantCulture)
                + " is outside the range of "
                + kind
                + " ("
                + min.ToString(CultureInfo.InvariantCulture)
                + " to "
                + max.ToString(CultureInfo.InvariantCulture)
                + ") (OT-CAT-110)";
            return false;
        }

        code = "";
        message = "";
        return true;
    }

    private static Slot Classify(
        TypeExpr expression,
        IReadOnlyList<string> parameters,
        IReadOnlyDictionary<string, CatalogEnum> enums
    )
    {
        switch (expression)
        {
            case NullableExpr nullable:
                if (nullable.Inner is NullableExpr)
                {
                    return IneligibleSlot.Instance;
                }

                var inner = Classify(nullable.Inner, parameters, enums);
                return inner is IneligibleSlot ? inner : new NullableSlot(inner);
            case KindExpr kind when kind.Kind == "boolean":
                return BoolSlot.Instance;
            case KindExpr kind when IntegerKinds.Contains(kind.Kind):
                return new IntSlot(kind.Kind);
            case KindExpr kind when kind.Kind == "string":
                return StringSlot.Instance;
            case NamedExpr named
                when named.Arguments.Count == 0 && Contains(parameters, named.Name):
                return IneligibleSlot.Instance;
            case NamedExpr named
                when named.Arguments.Count == 0 && enums.TryGetValue(named.Name, out var decl):
                return decl.IsFlags ? IneligibleSlot.Instance : new EnumSlot(decl);
            default:
                return IneligibleSlot.Instance;
        }
    }

    private static bool Contains(IReadOnlyList<string> parameters, string name)
    {
        foreach (var parameter in parameters)
        {
            if (parameter == name)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryInteger(object value, out BigInteger number)
    {
        if (value.GetType().IsEnum)
        {
            value = Convert.ChangeType(
                value,
                Enum.GetUnderlyingType(value.GetType()),
                CultureInfo.InvariantCulture
            );
        }

        switch (value)
        {
            case bool:
            case string:
            case char:
                number = default;
                return false;
            case byte b:
                number = b;
                return true;
            case sbyte b:
                number = b;
                return true;
            case short s:
                number = s;
                return true;
            case ushort s:
                number = s;
                return true;
            case int i:
                number = i;
                return true;
            case uint i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            case ulong l:
                number = l;
                return true;
            default:
                break;
        }

        if (value is IFormattable formattable)
        {
            var text = formattable.ToString(null, CultureInfo.InvariantCulture);
            if (
                text is not null
                && BigInteger.TryParse(
                    text,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out number
                )
            )
            {
                return true;
            }
        }

        number = default;
        return false;
    }

    private static string Shape(object value) =>
        value switch
        {
            bool => "boolean",
            string => "string",
            _ when value.GetType().IsEnum => "value",
            _ when TryInteger(value, out _) => "number",
            _ => "value",
        };

    private static string Article(string word) => "aeiouAEIOU".IndexOf(word[0]) >= 0 ? "an" : "a";

    private static bool HasAttribute(ISymbol symbol) =>
        symbol
            .GetAttributes()
            .Any(a =>
                a.AttributeClass is { } type
                && string.Equals(type.ToDisplayString(), ATTRIBUTE, StringComparison.Ordinal)
            );

    private static IParameterSymbol? MatchingParameter(IPropertySymbol property)
    {
        foreach (var constructor in property.ContainingType.InstanceConstructors)
        {
            foreach (var parameter in constructor.Parameters)
            {
                if (string.Equals(parameter.Name, property.Name, StringComparison.Ordinal))
                {
                    return parameter;
                }
            }
        }

        return null;
    }

    private static List<DefaultSource> Sources(IPropertySymbol property, Compilation compilation)
    {
        var found = new List<DefaultSource>();
        foreach (var reference in property.DeclaringSyntaxReferences)
        {
            switch (reference.GetSyntax())
            {
                case PropertyDeclarationSyntax { Initializer: { } clause }:
                    found.Add(FromClause("property initializer", clause, compilation));
                    break;
                case VariableDeclaratorSyntax { Initializer: { } clause }:
                    found.Add(FromClause("field initializer", clause, compilation));
                    break;
                default:
                    break;
            }
        }

        foreach (var field in property.ContainingType.GetMembers().OfType<IFieldSymbol>())
        {
            if (
                field.IsImplicitlyDeclared
                || !string.Equals(field.Name, property.Name, StringComparison.Ordinal)
            )
            {
                continue;
            }

            foreach (var reference in field.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is VariableDeclaratorSyntax { Initializer: { } clause })
                {
                    found.Add(FromClause("field initializer", clause, compilation));
                }
            }
        }

        foreach (var constructor in property.ContainingType.InstanceConstructors)
        {
            if (constructor.IsImplicitlyDeclared)
            {
                continue;
            }

            foreach (var parameter in constructor.Parameters)
            {
                if (!string.Equals(parameter.Name, property.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (parameter.HasExplicitDefaultValue)
                {
                    found.Add(
                        new DefaultSource(
                            "constructor parameter",
                            true,
                            parameter.ExplicitDefaultValue
                        )
                    );
                }
                else if (HasDefaultSyntax(parameter))
                {
                    found.Add(new DefaultSource("constructor parameter", false, null));
                }
            }
        }

        return found;
    }

    private static DefaultSource FromClause(
        string kind,
        EqualsValueClauseSyntax clause,
        Compilation compilation
    )
    {
        var constant = compilation
            .GetSemanticModel(clause.SyntaxTree)
            .GetConstantValue(clause.Value);
        return constant.HasValue
            ? new DefaultSource(kind, true, constant.Value)
            : new DefaultSource(kind, false, null);
    }

    private static bool HasDefaultSyntax(IParameterSymbol parameter)
    {
        foreach (var reference in parameter.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is ParameterSyntax { Default: not null })
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameConstant(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is bool leftFlag && right is bool rightFlag)
        {
            return leftFlag == rightFlag;
        }

        if (left is string leftText && right is string rightText)
        {
            return string.Equals(leftText, rightText, StringComparison.Ordinal);
        }

        return TryInteger(left, out var leftNumber)
            && TryInteger(right, out var rightNumber)
            && leftNumber == rightNumber;
    }

    private static string Format(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        if (value is bool flag)
        {
            return flag ? "true" : "false";
        }

        if (value is string text)
        {
            return CatalogJson.Quote(text);
        }

        if (TryInteger(value, out var number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        return value.ToString() ?? "value";
    }

    private readonly struct DefaultSource(string kind, bool constant, object? value)
    {
        internal string Kind { get; } = kind;
        internal bool Constant { get; } = constant;
        internal object? Value { get; } = value;
    }

    private abstract class Slot;

    private sealed class IneligibleSlot : Slot
    {
        internal static readonly IneligibleSlot Instance = new();
    }

    private sealed class BoolSlot : Slot
    {
        internal static readonly BoolSlot Instance = new();
    }

    private sealed class IntSlot(string kind) : Slot
    {
        internal string Kind { get; } = kind;
    }

    private sealed class StringSlot : Slot
    {
        internal static readonly StringSlot Instance = new();
    }

    private sealed class EnumSlot(CatalogEnum decl) : Slot
    {
        internal CatalogEnum Decl { get; } = decl;
    }

    private sealed class NullableSlot(Slot inner) : Slot
    {
        internal Slot Inner { get; } = inner;
    }
}
