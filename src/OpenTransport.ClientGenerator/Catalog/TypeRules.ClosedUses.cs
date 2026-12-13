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

    private int _reachWork;
    private bool _reachReported;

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

        var named = new HashSet<string>(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in _objects.Values)
        {
            var parameters = new HashSet<string>(o.Parameters, StringComparer.Ordinal);
            foreach (var (_, expression) in TemplateExpressions(o))
            {
                CollectUses(expression, parameters, named, expanded);
            }
        }

        foreach (var text in serviceExpressions)
        {
            if (TypeExpressions.TryParse(text, out _) is { } expression)
            {
                CollectUses(expression, _noParameters, named, expanded);
            }
        }

        var reached = usable.ToDictionary(
            u => u.Index,
            u =>
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                CollectUses(u.Use, _noParameters, set, new HashSet<string>(StringComparer.Ordinal));
                return set;
            }
        );
        foreach (var (index, use) in usable)
        {
            var path = "/closedUses/" + Ordinal(index);
            if (named.Contains(use.Text))
            {
                Report(
                    "redundant-closed-use",
                    path,
                    $"'{use.Text}' is named by a member, a parent, a parameter, a request or a response, or reached by closing a template one of them names: closedUses lists only the closed uses nothing else names (OT-CAT-004)"
                );
                continue;
            }

            var other = usable.FirstOrDefault(o =>
                o.Index != index
                && reached[o.Index].Contains(use.Text)
                && (o.Index < index || !reached[index].Contains(o.Use.Text))
            );
            if (other.Use is not null)
            {
                Report(
                    "redundant-closed-use",
                    path,
                    $"'{use.Text}' is named or reached by the entry '{uses[other.Index]}': closedUses lists only the closed uses nothing else names (OT-CAT-004)"
                );
            }
        }
    }

    private bool IsTemplate(string name, int arity) =>
        _objects.TryGetValue(name, out var obj)
        && !_unionBases.Contains(name)
        && obj.Parameters.Count == arity
        && arity > 0;

    /// <summary>
    /// Adds the closed uses of <paramref name="expression"/> to <paramref name="reached"/> (every closed generic in it that
    /// mentions none of <paramref name="parameters"/>), and those that closing each of them leads to.
    /// </summary>
    private void CollectUses(
        TypeExpr expression,
        IReadOnlySet<string> parameters,
        HashSet<string> reached,
        HashSet<string> expanded
    )
    {
        foreach (
            var use in NamedUses(expression)
                .Where(n =>
                    n.Args.Count > 0 && IsTemplate(n.Name, n.Args.Count) && !Mentions(n, parameters)
                )
        )
        {
            reached.Add(use.Text);
            if (expanded.Add(use.Text))
            {
                Expand(use, reached, expanded);
            }
        }
    }

    private void Expand(NamedExpr use, HashSet<string> reached, HashSet<string> expanded)
    {
        if (
            _nonRegular.Contains(use.Name)
            || _closureRefused.Contains(use.Name)
            || Size(use) > MAX_NODES
        )
        {
            return;
        }

        if (++_reachWork > MAX_WORK)
        {
            if (!_reachReported)
            {
                _reachReported = true;
                Report(
                    "generic-instantiation-limit",
                    "/closedUses",
                    $"the check of closedUses has closed {MAX_WORK} closed uses in this catalog and stops: the closures are too many to check (OT-CAT-022)"
                );
            }

            return;
        }

        var template = _objects[use.Name];
        var bindings = template
            .Parameters.Zip(use.Args)
            .ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
        foreach (var (_, expression) in TemplateExpressions(template))
        {
            CollectUses(Substitute(expression, bindings), _noParameters, reached, expanded);
        }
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
