// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenTransport.ClientGenerator.Catalog;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The compile-time checks of the stubs-only mode (<c>typesNamespace</c>): the generator cannot see the existing types, so
/// the generated code names them and the compiler of the project that holds the stubs is the check. One file says, for
/// every type of the catalog, that the type exists (it is a parameter of a method marked <c>WireRoots</c>, which is also
/// how the serialization generator of that project writes its codec), and, for every member of an object, that the
/// property exists with exactly the C# type the catalog gives it; for every parent, that the type derives from it; for
/// every enum, that its underlying type is the catalog's, that every member exists with the catalog's value and that the
/// codec of the project takes the catalog's rule for it, a flags mask or the declared values (which is <c>[Flags]</c> on the
/// existing enum or not). What a compiler cannot say (extra members or values, order) is not checked here: see
/// <c>docs/design/client-generator.md</c>.
/// </summary>
internal static class ExistingTypeChecks
{
    /// <summary>The name of the generated class and of its file.</summary>
    public const string NAME = "ExistingTypeChecks";

    private const string WIRE_ROOTS = "[global::OpenTransport.Serialization.Generated.WireRoots]";

    /// <summary>The file text, or <see langword="null"/> when the catalog has no type to check.</summary>
    public static string? Text(CatalogModel model, SizeBudget budget)
    {
        var ns = model.TypesNamespace!;
        var objects = model.Objects.Where(o => o.Parameters.Count == 0).ToList();
        var roots = objects
            .Where(o => !o.Abstract)
            .Select(o => o.Name)
            .Concat(model.Unions.Select(u => u.Name))
            .Concat(model.Enums.Select(e => e.Name))
            .Order(StringComparer.Ordinal)
            .Select(name => CSharpTypes.Qualify(name, ns))
            .ToList();
        if (roots.Count == 0 && objects.Count == 0)
        {
            return null;
        }

        var code = new CodeBuilder();
        code.Line(
            "/// <summary>Compile-time checks that the existing types are the types of the catalog; nothing calls them.</summary>"
        );
        code.Open($"internal abstract class {NAME}");
        if (roots.Count > 0)
        {
            code.Line(
                "/// <summary>Its parameters are the types of the catalog: each must exist, and each gets a codec in this assembly.</summary>"
            );
            code.Line(WIRE_ROOTS);
            code.Line("internal abstract void Roots(");
            for (var i = 0; i < roots.Count; i++)
            {
                code.Line($"    {roots[i]} root{i}{(i == roots.Count - 1 ? string.Empty : ",")}");
            }

            code.Line(");");
        }

        foreach (var o in objects.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            if (budget.Exceeded(code.Length))
            {
                break;
            }

            Members(code, o.Name, ns, o.Parent, o.Members);
        }

        foreach (var u in model.Unions.OrderBy(u => u.Name, StringComparer.Ordinal))
        {
            if (budget.Exceeded(code.Length))
            {
                break;
            }

            Members(code, u.Name, ns, null, u.Members);
        }

        foreach (var e in model.Enums.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (budget.Exceeded(code.Length))
            {
                break;
            }

            var type = CSharpTypes.Qualify(e.Name, ns);
            var underlying = DtoEmitter.EnumUnderlying(e.Underlying);
            code.Line();
            var check = Identifier(e.Name);
            code.Open($"internal static void Check_{check}()");
            // An enum is its integer on the wire: the underlying type fixes the width and the sign (enum minus enum is
            // that type), and each value below is a constant that is a compile error (division by constant zero, CS0020)
            // unless the member has the value of the catalog.
            code.Line($"Same(Of(default({type}) - default({type})), Expect<{underlying}>());");
            code.Close();
            // The serialization generator picks the rule of the codec from [Flags] alone: a flags mask when the attribute is
            // there, the declared values when it is not. The codec says which it picked as a constant, and this is a compile
            // error (division by constant zero) when that is not what the catalog says. The name cannot be the name of a member's
            // constant, Check_<Enum>_<Member>, whatever the members are called.
            code.Line(
                $"private const int CheckFlags_{check} = 1 / (global::OpenTransport.Serialization.Generated.{model.CodecStem(e.Name)}Codec.IsFlags == {(e.Flags ? "true" : "false")} ? 1 : 0);"
            );
            foreach (var m in e.Members)
            {
                var value = m.Value.ToString(CultureInfo.InvariantCulture);
                code.Line(
                    $"private const int Check_{check}_{DtoEmitter.Property(m.Name)} = 1 / ({type}.{DtoEmitter.Property(m.Name)} == ({type})({underlying}){value} ? 1 : 0);"
                );
            }
        }

        code.Line();
        code.Line("private readonly struct Slot<T>");
        code.Line("{");
        code.Line("}");
        code.Line();
        code.Line("private static Slot<T> Of<T>(T value) => default;");
        code.Line();
        code.Line("private static Slot<T> Expect<T>() => default;");
        code.Line();
        code.Line("private static void Same<T>(Slot<T> member, Slot<T> catalog)");
        code.Line("{");
        code.Line("}");
        code.Line();
        code.Line("private static void Derives<TBase>(TBase value)");
        code.Line("{");
        code.Line("}");
        code.Close();
        return code.ToString();
    }

    /// <summary>A type name as part of a method name; no name of a catalog holds an underscore (OT-CAT-010).</summary>
    private static string Identifier(string name) => name.Replace('.', '_');

    private static void Members(
        CodeBuilder code,
        string name,
        string ns,
        string? parent,
        IReadOnlyList<MemberDecl> members
    )
    {
        if (parent is null && members.Count == 0)
        {
            return;
        }

        code.Line();
        code.Open(
            $"internal static void Check_{Identifier(name)}({CSharpTypes.Qualify(name, ns)} value)"
        );
        if (parent is not null)
        {
            code.Line(
                $"Derives<{CSharpTypes.Map(TypeExpressions.TryParse(parent, out _)!, ns)}>(value);"
            );
        }

        foreach (var m in members.OrderBy(m => m.Position))
        {
            var type = CSharpTypes.Map(TypeExpressions.TryParse(m.Type, out _)!, ns);
            code.Line($"Same(Of(value.{DtoEmitter.Property(m.Name)}), Expect<{type}>());");
        }

        code.Close();
    }
}
