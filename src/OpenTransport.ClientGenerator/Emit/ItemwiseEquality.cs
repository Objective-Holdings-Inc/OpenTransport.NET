// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Collections.Generic;
using OpenTransport.ClientGenerator.Catalog;

namespace OpenTransport.ClientGenerator.Emit;

/// <summary>
/// The code that makes a record compare its collection members by their items (OT-WIRE-408): one private static method
/// pair per distinct collection shape of a type, named with a leading underscore (a wire name cannot hold one, so no
/// property can collide), and the expressions that call them. A list compares in order, a map by count and lookup of
/// every key and hashes with an order-independent sum, <c>bytes</c> by its content, and a <c>uri</c> by the ordinal
/// comparison of its original text (the equality of <c>System.Uri</c> ignores the case of the host and the fragment, and
/// is not the equality of the value, OT-WIRE-420). Everything else, a nested DTO, an enum, a scalar or a type parameter, uses <c>EqualityComparer&lt;T&gt;.Default</c>.
/// </summary>
internal sealed class ItemwiseEquality
{
    private const string HASH_CODE = "global::System.HashCode";
    private const string COMPARER = "global::System.Collections.Generic.EqualityComparer";
    private const string ORDINAL = "global::System.StringComparer.Ordinal";

    private readonly Dictionary<string, int> _index = new(System.StringComparer.Ordinal);
    private readonly List<TypeExpr> _shapes = [];
    private readonly IReadOnlySet<string> _typeParameters;

    public ItemwiseEquality(IReadOnlySet<string>? typeParameters = null) =>
        _typeParameters = typeParameters ?? new HashSet<string>(System.StringComparer.Ordinal);

    /// <summary>True when the type is one of the enclosing record's own type parameters (OT-WIRE-420).</summary>
    public bool IsTypeParameter(TypeExpr type) =>
        CSharpTypes.WithoutNullable(type) is NamedExpr { Args.Count: 0 } named
        && _typeParameters.Contains(named.Name);

    /// <summary>The expression that is true when <paramref name="left"/> and <paramref name="right"/>, both of type <paramref name="type"/>, are equal.</summary>
    public string Equal(TypeExpr type, string left, string right) =>
        CSharpTypes.IsDeep(type)
            ? $"_Equals{Shape(CSharpTypes.WithoutNullable(type))}({left}, {right})"
        : CSharpTypes.IsUri(type)
            ? $"{ORDINAL}.Equals({left}?.OriginalString, {right}?.OriginalString)"
        : IsTypeParameter(type)
            ? $"(typeof({CSharpTypes.Map(CSharpTypes.WithoutNullable(type))}) == typeof(global::System.Uri) ? {ORDINAL}.Equals(((global::System.Uri?)(object?){left})?.OriginalString, ((global::System.Uri?)(object?){right})?.OriginalString) : {COMPARER}<{CSharpTypes.Map(type)}>.Default.Equals({left}, {right}))"
        : $"{COMPARER}<{CSharpTypes.Map(type)}>.Default.Equals({left}, {right})";

    /// <summary>The statement that adds <paramref name="value"/> of type <paramref name="type"/> to the <c>HashCode</c> named <paramref name="hash"/>.</summary>
    public string AddToHash(TypeExpr type, string hash, string value) =>
        CSharpTypes.IsDeep(type)
            ? $"{hash}.Add(_Hash{Shape(CSharpTypes.WithoutNullable(type))}({value}));"
        : CSharpTypes.IsUri(type) ? $"{hash}.Add({value}?.OriginalString, {ORDINAL});"
        : IsTypeParameter(type)
            ? $"if (typeof({CSharpTypes.Map(CSharpTypes.WithoutNullable(type))}) == typeof(global::System.Uri)) {{ {hash}.Add(((global::System.Uri?)(object?){value})?.OriginalString, {ORDINAL}); }} else {{ {hash}.Add({value}); }}"
        : $"{hash}.Add({value});";

    /// <summary>
    /// The expression that copies <paramref name="value"/> of type <paramref name="type"/> into a collection the record owns
    /// (a read-only copy, nested collections included), or <paramref name="value"/> itself when it holds no collection.
    /// </summary>
    public string Freeze(TypeExpr type, string value) =>
        CSharpTypes.IsDeep(type)
            ? $"_Freeze{Shape(CSharpTypes.WithoutNullable(type))}({value})"
            : value;

    /// <summary>Writes the helper methods of every shape used so far.</summary>
    public void WriteHelpers(CodeBuilder code, SizeBudget budget)
    {
        for (var n = 0; n < _shapes.Count && !budget.Exceeded(code.Length); n++)
        {
            code.Line();
            WriteFreeze(code, n, _shapes[n]);
            code.Line();
            switch (_shapes[n])
            {
                case KindExpr:
                    WriteBytes(code, n);
                    break;
                case ListExpr list:
                    WriteList(code, n, list);
                    break;
                case MapExpr map:
                    WriteMap(code, n, map);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// The copy a record takes of a collection it is given: a <c>ReadOnlyCollection</c> over a private array, a
    /// <c>ReadOnlyDictionary</c> over a private <c>Dictionary</c> with the default comparer, a cloned byte array, and the
    /// same for every collection inside. A null stays null (the writer refuses it).
    /// </summary>
    private void WriteFreeze(CodeBuilder code, int n, TypeExpr shape)
    {
        var type = CSharpTypes.Map(shape);
        code.Open($"private static {type}? _Freeze{n}({type}? value)");
        code.Line("if (value is null)");
        code.Line("{");
        code.Line("    return null;");
        code.Line("}");
        code.Line();
        switch (shape)
        {
            case KindExpr:
                code.Line("return (byte[])value.Clone();");
                break;
            case ListExpr list:
                var item = CSharpTypes.Map(list.Item);
                code.Line($"var items = new {item}[value.Count];");
                code.Open("for (var i = 0; i < items.Length; i++)");
                code.Line($"items[i] = {FreezeItem(list.Item, "value[i]")};");
                code.Close();
                code.Line();
                code.Line(
                    $"return new global::System.Collections.ObjectModel.ReadOnlyCollection<{item}>(items);"
                );
                break;
            case MapExpr map:
                var key = map.UuidKeys ? "global::System.Guid" : "string";
                var element = CSharpTypes.Map(map.Value);
                code.Line(
                    $"var copy = new global::System.Collections.Generic.Dictionary<{key}, {element}>(value.Count);"
                );
                code.Open("foreach (var pair in value)");
                code.Line($"copy.Add(pair.Key, {FreezeItem(map.Value, "pair.Value")});");
                code.Close();
                code.Line();
                code.Line(
                    $"return new global::System.Collections.ObjectModel.ReadOnlyDictionary<{key}, {element}>(copy);"
                );
                break;
            default:
                break;
        }

        code.Close();
    }

    /// <summary>The freeze of an element: the helper of its shape (its result is non-null when the element is), or the element.</summary>
    private string FreezeItem(TypeExpr type, string value) =>
        CSharpTypes.IsDeep(type)
            ? $"_Freeze{Shape(CSharpTypes.WithoutNullable(type))}({value}){(type is NullableExpr ? string.Empty : "!")}"
            : value;

    private int Shape(TypeExpr shape)
    {
        var key = CSharpTypes.Map(shape);
        if (_index.TryGetValue(key, out var existing))
        {
            return existing;
        }

        // The shapes inside are numbered first, so a helper only calls helpers of a lower number.
        switch (shape)
        {
            case ListExpr list when CSharpTypes.IsDeep(list.Item):
                _ = Shape(CSharpTypes.WithoutNullable(list.Item));
                break;
            case MapExpr map when CSharpTypes.IsDeep(map.Value):
                _ = Shape(CSharpTypes.WithoutNullable(map.Value));
                break;
            default:
                break;
        }

        var number = _shapes.Count;
        _shapes.Add(shape);
        _index[key] = number;
        return number;
    }

    private static void WriteBytes(CodeBuilder code, int n)
    {
        code.Line($"private static bool _Equals{n}(byte[]? a, byte[]? b) =>");
        code.Line(
            "    ReferenceEquals(a, b) || (a is not null && b is not null && global::System.MemoryExtensions.SequenceEqual<byte>((global::System.ReadOnlySpan<byte>)a, b));"
        );
        code.Line();
        code.Open($"private static int _Hash{n}(byte[]? a)");
        code.Line("if (a is null)");
        code.Line("{");
        code.Line("    return 0;");
        code.Line("}");
        code.Line();
        code.Line($"var hash = new {HASH_CODE}();");
        code.Line("hash.AddBytes(a);");
        code.Line("return hash.ToHashCode();");
        code.Close();
    }

    private void WriteList(CodeBuilder code, int n, ListExpr list)
    {
        var type = CSharpTypes.Map(list);
        code.Open($"private static bool _Equals{n}({type}? a, {type}? b)");
        code.Line("if (ReferenceEquals(a, b))");
        code.Line("{");
        code.Line("    return true;");
        code.Line("}");
        code.Line();
        code.Line("if (a is null || b is null || a.Count != b.Count)");
        code.Line("{");
        code.Line("    return false;");
        code.Line("}");
        code.Line();
        code.Open("for (var i = 0; i < a.Count; i++)");
        code.Open($"if (!{Equal(list.Item, "a[i]", "b[i]")})");
        code.Line("return false;");
        code.Close();
        code.Close();
        code.Line();
        code.Line("return true;");
        code.Close();
        code.Line();
        code.Open($"private static int _Hash{n}({type}? a)");
        code.Line("if (a is null)");
        code.Line("{");
        code.Line("    return 0;");
        code.Line("}");
        code.Line();
        code.Line($"var hash = new {HASH_CODE}();");
        code.Line("hash.Add(a.Count);");
        code.Open("for (var i = 0; i < a.Count; i++)");
        code.Line(AddToHash(list.Item, "hash", "a[i]"));
        code.Close();
        code.Line();
        code.Line("return hash.ToHashCode();");
        code.Close();
    }

    private void WriteMap(CodeBuilder code, int n, MapExpr map)
    {
        var type = CSharpTypes.Map(map);
        code.Open($"private static bool _Equals{n}({type}? a, {type}? b)");
        code.Line("if (ReferenceEquals(a, b))");
        code.Line("{");
        code.Line("    return true;");
        code.Line("}");
        code.Line();
        code.Line("if (a is null || b is null || a.Count != b.Count)");
        code.Line("{");
        code.Line("    return false;");
        code.Line("}");
        code.Line();
        code.Open("foreach (var pair in a)");
        code.Open(
            $"if (!b.TryGetValue(pair.Key, out var other) || !{Equal(map.Value, "pair.Value", "other")})"
        );
        code.Line("return false;");
        code.Close();
        code.Close();
        code.Line();
        code.Line("return true;");
        code.Close();
        code.Line();
        code.Open($"private static int _Hash{n}({type}? a)");
        code.Line("if (a is null)");
        code.Line("{");
        code.Line("    return 0;");
        code.Line("}");
        code.Line();
        code.Line("// The order of a map is not part of its value, so the entries are summed.");
        code.Line("var sum = 0;");
        code.Open("foreach (var pair in a)");
        code.Line("var entry = new " + HASH_CODE + "();");
        code.Line("entry.Add(pair.Key);");
        code.Line(AddToHash(map.Value, "entry", "pair.Value"));
        code.Line("sum = unchecked(sum + entry.ToHashCode());");
        code.Close();
        code.Line();
        code.Line($"var hash = new {HASH_CODE}();");
        code.Line("hash.Add(a.Count);");
        code.Line("hash.Add(sum);");
        code.Line("return hash.ToHashCode();");
        code.Close();
    }
}
