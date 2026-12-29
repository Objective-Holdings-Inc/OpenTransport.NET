// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>The <c>closedUses</c> of a catalog (OT-CAT-004).</summary>
internal sealed partial class TypeRules
{
    private static readonly IReadOnlySet<string> _noParameters = new HashSet<string>(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Checks the <c>closedUses</c> of a catalog (OT-CAT-004): each is a type expression that closes a declared template,
    /// no other expression of the catalog names or reaches it, and they are ascending by the bytes of their text.
    /// <paramref name="serviceExpressions"/> are the parameter, request and response types of the operations.
    /// </summary>
    public void CheckClosedUses(IReadOnlyList<string> uses, IEnumerable<string> serviceExpressions)
    {
        var usable = new List<(int Index, NamedExpr Use)>();
        for (var i = 0; i < uses.Count; i++)
        {
            var path = "/closedUses/" + Ordinal(i);
            var before = _findings.Count;
            var expression = CheckExpression(uses[i], path, _noParameters);
            if (expression is not null && !IsUseOrReported(expression))
            {
                Report(
                    "invalid-closed-use",
                    path,
                    $"'{expression.Text}' does not close a template: a closed use is the name of a generic type with its arguments, such as Page<int32> (OT-CAT-004)"
                );
            }

            if (
                _findings.Count == before
                && expression is NamedExpr { Args.Count: > 0 } use
                && IsTemplate(use.Name, use.Args.Count)
            )
            {
                usable.Add((i, use));
            }
        }

        if (
            uses.Zip(uses.Skip(1))
                .Any(pair => MemberOrder.CompareBytes(pair.First, pair.Second) > 0)
        )
        {
            Report(
                "closed-use-order",
                "/closedUses",
                "the closed uses are not listed ascending by the UTF-8 bytes of their text (OT-CAT-004)"
            );
        }

        CheckRedundantClosedUses(uses, usable, serviceExpressions);
    }

    /// <summary>
    /// OT-CAT-004: <c>closedUses</c> is the minimal set. An entry that a member, a parent, a parameter, a request or a
    /// response names, that closing a template for one of those reaches, or that another entry names or reaches, is
    /// refused; of two entries that reach each other, the later one is.
    /// </summary>
    private void CheckRedundantClosedUses(
        IReadOnlyList<string> uses,
        List<(int Index, NamedExpr Use)> usable,
        IEnumerable<string> serviceExpressions
    )
    {
        if (usable.Count == 0)
        {
            return;
        }

        // A closed use is an integer id, given once by its structure and never by its text, which can be millions of
        // characters long (OT-CAT-022). What a use leads to is found once per use, and each walk marks the ids it meets with
        // its own stamp, so no walk allocates a set of uses.
        var named = new List<int>();
        var marks = new List<int>();
        var roots = new List<int>();
        foreach (var o in _objects.Values)
        {
            var parameters = new HashSet<string>(o.Parameters, StringComparer.Ordinal);
            foreach (var (_, expression) in TemplateExpressions(o))
            {
                roots.AddRange(DirectUseIds(expression, parameters));
            }
        }

        foreach (var text in serviceExpressions)
        {
            if (TypeExpressions.TryParse(text, out _) is { } expression)
            {
                roots.AddRange(DirectUseIds(expression, _noParameters));
            }
        }

        Mark(roots, named, 1);
        var entryIds = usable.Select(u => IdOf(u.Use)).ToList();
        // reaches[k][j]: the entry k names or reaches the use of the entry j (an entry reaches its own use).
        var reaches = new bool[usable.Count][];
        for (var k = 0; k < usable.Count; k++)
        {
            var stamp = k + 2;
            // the entry itself and every closed use in its arguments, and what closing each leads to
            Mark(DirectUseIds(usable[k].Use, _noParameters), marks, stamp);
            reaches[k] = [.. entryIds.Select(id => id < marks.Count && marks[id] == stamp)];
        }

        for (var k = 0; k < usable.Count; k++)
        {
            var (index, use) = usable[k];
            var path = "/closedUses/" + Ordinal(index);
            if (entryIds[k] < named.Count && named[entryIds[k]] == 1)
            {
                Report(
                    "redundant-closed-use",
                    path,
                    $"'{use.Text}' is named by a member, a parent, a parameter, a request or a response, or reached by closing a template one of them names: closedUses lists only the closed uses nothing else names (OT-CAT-004)"
                );
                continue;
            }

            for (var j = 0; j < usable.Count; j++)
            {
                if (j != k && reaches[j][k] && (j < k || !reaches[k][j]))
                {
                    Report(
                        "redundant-closed-use",
                        path,
                        $"'{use.Text}' is named or reached by the entry '{uses[usable[j].Index]}': closedUses lists only the closed uses nothing else names (OT-CAT-004)"
                    );
                    break;
                }
            }
        }
    }

    private bool IsTemplate(string name, int arity) =>
        _objects.TryGetValue(name, out var obj)
        && !_unionBases.Contains(name)
        && obj.Parameters.Count == arity
        && arity > 0;

    private readonly Dictionary<TypeExpr, int> _useIds = new(StructuralComparer.Instance);
    private readonly List<NamedExpr> _usesById = [];
    private readonly List<int[]?> _leadsTo = [];

    /// <summary>The id of the closed use <paramref name="use"/>: the same for every use of the same structure.</summary>
    private int IdOf(NamedExpr use)
    {
        if (!_useIds.TryGetValue(use, out var id))
        {
            id = _usesById.Count;
            _useIds[use] = id;
            _usesById.Add(use);
            _leadsTo.Add(null);
        }

        return id;
    }

    /// <summary>The ids of the closed generics in <paramref name="expression"/> that mention none of <paramref name="parameters"/>.</summary>
    private IEnumerable<int> DirectUseIds(TypeExpr expression, IReadOnlySet<string> parameters) =>
        NamedUses(expression)
            .Where(n =>
                n.Args.Count > 0 && IsTemplate(n.Name, n.Args.Count) && !Mentions(n, parameters)
            )
            .Select(IdOf);

    /// <summary>
    /// Marks every id of <paramref name="roots"/> and every id that closing leads to with <paramref name="stamp"/>. An id
    /// that has the stamp already has been followed. An explicit stack: the depth of the closings costs no stack.
    /// </summary>
    private void Mark(IEnumerable<int> roots, List<int> marks, int stamp)
    {
        var pending = new Stack<int>();
        void Visit(int id)
        {
            while (marks.Count <= id)
            {
                marks.Add(0);
            }

            if (marks[id] != stamp)
            {
                marks[id] = stamp;
                pending.Push(id);
            }
        }

        foreach (var id in roots)
        {
            Visit(id);
        }

        while (pending.Count > 0)
        {
            foreach (var next in LeadsTo(pending.Pop()))
            {
                Visit(next);
            }
        }
    }

    /// <summary>
    /// The ids of the closed uses that closing <paramref name="id"/> leads to, found once per use. They are those OT-CAT-022
    /// closed: one it refused, or did not close, reaches none.
    /// </summary>
    private int[] LeadsTo(int id)
    {
        if (_leadsTo[id] is { } known)
        {
            return known;
        }

        var use = _usesById[id];
        var found = new List<int>();
        if (WasClosed(use) && !_closingStopped)
        {
            var template = _objects[use.Name];
            var bindings = template
                .Parameters.Zip(use.Args)
                .ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
            foreach (var (_, expression) in TemplateExpressionsOf(template))
            {
                found.AddRange(
                    NamedUses(Substitute(expression, bindings))
                        .Where(n => n.Args.Count > 0 && IsTemplate(n.Name, n.Args.Count))
                        .Select(IdOf)
                );
            }
        }

        return _leadsTo[id] = [.. found.Distinct()];
    }

    private static bool Mentions(TypeExpr expression, IReadOnlySet<string> parameters) =>
        (expression is NamedExpr { Args.Count: 0 } named && parameters.Contains(named.Name))
        || Children(expression).Any(c => Mentions(c, parameters));

    /// <summary>
    /// True when the expression names a template with arguments, or is a fault that <see cref="CheckExpression"/> has already
    /// reported: an undeclared name, or a template named without its arguments.
    /// </summary>
    private bool IsUseOrReported(TypeExpr expression) =>
        expression switch
        {
            NamedExpr { Args.Count: > 0 } => true,
            NamedExpr named when !_declared.Contains(named.Name) => true,
            NamedExpr named => _objects.TryGetValue(named.Name, out var obj)
                && !_unionBases.Contains(named.Name)
                && obj.Parameters.Count > 0,
            _ => false,
        };
}
