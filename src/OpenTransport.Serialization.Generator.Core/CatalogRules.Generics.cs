// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenTransport.Serialization.Generator;

/// <summary>Closed uses, the minimal <c>closedUses</c> (OT-CAT-004) and the finite-value rule (OT-CAT-023).</summary>
internal sealed partial class CatalogRules
{
    /// <summary>The most distinct closed uses one use site may lead to, and the most nodes one closed expression may have (OT-CAT-022).</summary>
    private const int MAX_INSTANTIATIONS = 512;
    private const int MAX_NODES = 1024;

    /// <summary>The most closed uses the finite-value pass visits in one catalog.</summary>
    private const int MAX_WORK = 100_000;

    private bool _limitReported;

    /// <summary>
    /// Every closed use that <paramref name="seed"/> leads to: itself, the uses its arguments hold, and, for each, the uses that
    /// closing its template makes in a member or the parent. Closing is checked as it goes: the closed member must not nest
    /// deeper than 64 levels, and one use site leads to at most 512 closed uses of at most 1,024 parts.
    /// </summary>
    private Dictionary<string, NamedExpr> Reach(NamedExpr seed, ISymbol? at)
    {
        var visited = new Dictionary<string, NamedExpr>(StringComparer.Ordinal);
        Close(seed, seed, at, visited);
        return visited;
    }

    private void Close(
        NamedExpr seed,
        NamedExpr use,
        ISymbol? at,
        Dictionary<string, NamedExpr> visited
    )
    {
        if (visited.ContainsKey(use.Text))
        {
            return;
        }

        if (visited.Count >= MAX_INSTANTIATIONS || use.Size > MAX_NODES)
        {
            // one finding is enough: the catalog has too many closed uses, and every further one would say it again
            if (!_limitReported)
            {
                _limitReported = true;
                Generic(
                    at,
                    "generic-instantiation-limit",
                    "closing '"
                        + seed.Text
                        + "' leads to more than "
                        + MAX_INSTANTIATIONS.ToString(CultureInfo.InvariantCulture)
                        + " closed types or an expression of more than "
                        + MAX_NODES.ToString(CultureInfo.InvariantCulture)
                        + " parts (OT-CAT-022)"
                );
            }

            return;
        }

        visited[use.Text] = use;
        foreach (var inner in ClosedUsesIn(use).Where(n => n.Text != use.Text))
        {
            Close(seed, inner, at, visited);
        }

        if (!_templates.TryGetValue(use.Name, out var template))
        {
            return;
        }

        var bindings = template
            .Parameters.Zip(use.Arguments, (parameter, argument) => (parameter, argument))
            .ToDictionary(p => p.parameter, p => p.argument, StringComparer.Ordinal);
        foreach (var expression in Expressions(template))
        {
            var closed = expression.Substitute(bindings);
            if (
                closed.Depth > MAX_NESTING
                && expression.Depth <= MAX_NESTING
                && use.Depth <= MAX_NESTING
            )
            {
                Generic(
                    template.Symbol,
                    "type-nesting-too-deep",
                    "closing '"
                        + use.Text
                        + "' makes a type of '"
                        + template.Name
                        + "' nest "
                        + closed.Depth.ToString(CultureInfo.InvariantCulture)
                        + " levels and the most is "
                        + MAX_NESTING.ToString(CultureInfo.InvariantCulture)
                        + " (OT-CAT-053)"
                );
            }

            foreach (var inner in ClosedUsesIn(closed))
            {
                Close(seed, inner, at, visited);
            }
        }
    }

    /// <summary>The uses of a generic inside <paramref name="expression"/> (itself included), outermost first.</summary>
    private static IEnumerable<NamedExpr> ClosedUsesIn(TypeExpr expression) =>
        expression.Nodes().OfType<NamedExpr>().Where(n => n.Arguments.Count > 0);

    private static void AddOperationClosedUses(
        CatalogOperation op,
        Dictionary<string, (NamedExpr Use, ISymbol? At)> named
    )
    {
        foreach (var param in op.Parameters)
        {
            AddExpressionClosedUses(param.Type, param.Symbol ?? op.Symbol, named);
        }

        if (op.Request is not null)
        {
            AddExpressionClosedUses(op.Request, op.Symbol, named);
        }

        if (op.Response is not null)
        {
            AddExpressionClosedUses(op.Response, op.Symbol, named);
        }
    }

    private static void AddExpressionClosedUses(
        TypeExpr expression,
        ISymbol? at,
        Dictionary<string, (NamedExpr Use, ISymbol? At)> named
    )
    {
        foreach (var use in ClosedUsesIn(expression))
        {
            if (!named.ContainsKey(use.Text))
            {
                named[use.Text] = (use, at);
            }
        }
    }

    /// <summary>
    /// The minimal <c>closedUses</c> (OT-CAT-004): a candidate is dropped when the catalog names it or reaches it by closing a
    /// template, or when another candidate holds it or closes to it; of two candidates that reach each other the later one is
    /// dropped.
    /// </summary>
    private void ReduceClosedUses(IReadOnlyList<NamedExpr> candidates)
    {
        var named = new Dictionary<string, (NamedExpr Use, ISymbol? At)>(StringComparer.Ordinal);
        foreach (var type in _document.Types)
        {
            IReadOnlyList<string> parameters = type is CatalogObject o ? o.Parameters : [];
            var held = OwnMembers(type).Select(m => (m.Type, At: (ISymbol?)m.Symbol)).ToList();
            if (type is CatalogObject { Parent: { } parent })
            {
                held.Add((parent, type.Symbol));
            }

            foreach (var (expression, at) in held)
            {
                foreach (
                    var use in ClosedUsesIn(expression)
                        .Where(n => !TypeExpressions.HasParameter(n, parameters.ToList()))
                )
                {
                    if (!named.ContainsKey(use.Text))
                    {
                        named[use.Text] = (use, at);
                    }
                }
            }
        }

        foreach (var service in _document.Services)
        {
            foreach (var op in service.Operations)
            {
                AddOperationClosedUses(op, named);
            }

            foreach (var hub in service.Hubs)
            {
                if (hub.Record is { } record)
                {
                    AddExpressionClosedUses(record.RecordType, record.Symbol ?? hub.Symbol, named);
                    AddExpressionClosedUses(record.PatchType, record.Symbol ?? hub.Symbol, named);
                }

                foreach (var op in hub.Operations)
                {
                    AddOperationClosedUses(op, named);
                }
            }
        }

        var reachedByCatalog = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (use, at) in named.Values)
        {
            reachedByCatalog.UnionWith(Reach(use, at).Keys);
        }

        var ordered = candidates
            .OrderBy(c => c.Text, Comparer<string>.Create(MemberOrdering.CompareUtf8))
            .Where(c => !reachedByCatalog.Contains(c.Text))
            .ToList();
        var reaches = ordered.ToDictionary(
            c => c.Text,
            c => new HashSet<string>(Reach(c, null).Keys, StringComparer.Ordinal),
            StringComparer.Ordinal
        );
        for (var i = 0; i < ordered.Count; i++)
        {
            var candidate = ordered[i];
            var redundant = false;
            for (var j = 0; j < ordered.Count && !redundant; j++)
            {
                var other = ordered[j];
                if (j == i || !reaches[other.Text].Contains(candidate.Text))
                {
                    continue;
                }

                var mutual = reaches[candidate.Text].Contains(other.Text);
                redundant = !mutual || j < i;
            }

            if (!redundant)
            {
                _document.ClosedUses.Add(candidate);
            }
        }

        foreach (var use in _document.ClosedUses)
        {
            CheckExpression(use, null, "the closed use '" + use.Text + "'", new List<string>());
        }

        if (_document.ClosedUses.Count > MAX_CLOSED_USES)
        {
            Generic(
                null,
                "schema",
                "the catalog has "
                    + _document.ClosedUses.Count.ToString(CultureInfo.InvariantCulture)
                    + " closedUses and the most is "
                    + MAX_CLOSED_USES.ToString(CultureInfo.InvariantCulture)
                    + " (OT-CAT-004)"
            );
        }
    }

    /// <summary>
    /// OT-CAT-023: every type needs a finite value. A node is a declared type or one closed use of a template; it has a value
    /// when everything its required members name has one. A list, a map and a nullable slot can be empty and need nothing; a
    /// union needs one case; a case needs the members of its union base.
    /// </summary>
    private void CheckFiniteValues()
    {
        var nodes = new Dictionary<string, (List<string> Needs, bool AnyOf)>(
            StringComparer.Ordinal
        );
        var queue = new Queue<NamedExpr>();
        foreach (var @object in _objects.Values)
        {
            queue.Enqueue(
                new NamedExpr(
                    @object.Name,
                    [.. @object.Parameters.Select(p => (TypeExpr)new NamedExpr(p, []))]
                )
            );
        }

        foreach (var union in _unions.Values)
        {
            queue.Enqueue(new NamedExpr(union.Name, []));
        }

        var work = 0;
        while (queue.Count > 0)
        {
            var use = queue.Dequeue();
            if (nodes.ContainsKey(use.Text))
            {
                continue;
            }

            if (work++ >= MAX_WORK)
            {
                Generic(
                    null,
                    "generic-instantiation-limit",
                    "the finite-value check has visited "
                        + MAX_WORK.ToString(CultureInfo.InvariantCulture)
                        + " closed uses in this catalog and stops at '"
                        + use.Name
                        + "' (OT-CAT-022)"
                );
                return;
            }

            if (use.Size > MAX_NODES)
            {
                nodes[use.Text] = ([], false);
                continue;
            }

            var isBase = use.Name.StartsWith("@", StringComparison.Ordinal);
            var typeName = isBase ? use.Name.Substring(1) : use.Name;
            if (!isBase && _unions.TryGetValue(use.Name, out var union))
            {
                var cases = union.Cases.Select(c => new NamedExpr(c.Type, [])).ToList();
                nodes[use.Text] = ([.. cases.Select(c => c.Text)], true);
                cases.ForEach(queue.Enqueue);
                continue;
            }

            IReadOnlyList<string> parameters;
            IEnumerable<TypeExpr> members;
            TypeExpr? parent = null;
            if (isBase && _unions.TryGetValue(typeName, out var unionBase))
            {
                parameters = [];
                members = unionBase.Members.Select(m => m.Type);
            }
            else if (_objects.TryGetValue(typeName, out var @object))
            {
                parameters = @object.Parameters;
                members = @object.Members.Select(m => m.Type);
                parent = @object.Parent;
            }
            else
            {
                nodes[use.Text] = ([], false);
                continue;
            }

            var bindings = parameters
                .Zip(use.Arguments, (parameter, argument) => (parameter, argument))
                .ToDictionary(p => p.parameter, p => p.argument, StringComparer.Ordinal);
            var needs = new List<NamedExpr>();
            foreach (var member in members)
            {
                if (member.Substitute(bindings) is NamedExpr required && IsDeclared(required.Name))
                {
                    needs.Add(required);
                }
            }

            if (parent?.Substitute(bindings) is NamedExpr parentUse)
            {
                needs.Add(
                    _unions.ContainsKey(parentUse.Name)
                        ? new NamedExpr("@" + parentUse.Name, [])
                        : parentUse
                );
            }

            nodes[use.Text] = ([.. needs.Select(n => n.Text)], false);
            needs.ForEach(queue.Enqueue);
        }

        var inhabited = Inhabited(nodes);
        foreach (var @object in _objects.Values.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            var key = new NamedExpr(
                @object.Name,
                [.. @object.Parameters.Select(p => (TypeExpr)new NamedExpr(p, []))]
            ).Text;
            if (nodes.ContainsKey(key) && !inhabited.Contains(key))
            {
                Fault(
                    OtsDiagnostics.UninhabitableType,
                    @object.Symbol,
                    "uninhabitable-type",
                    "'"
                        + @object.Name
                        + "' has no finite value: its required members lead back to itself; make one of them nullable or a list"
                );
            }
        }

        foreach (var union in _unions.Values.OrderBy(u => u.Name, StringComparer.Ordinal))
        {
            if (nodes.ContainsKey(union.Name) && !inhabited.Contains(union.Name))
            {
                Fault(
                    OtsDiagnostics.UninhabitableType,
                    union.Symbol,
                    "uninhabitable-type",
                    "'" + union.Name + "' has no finite value: none of its cases has one"
                );
            }
        }
    }

    private bool IsDeclared(string name) =>
        _objects.ContainsKey(name) || _unions.ContainsKey(name) || _enums.Contains(name);

    /// <summary>The nodes that have a value: a worklist over the reverse edges, linear in nodes and edges.</summary>
    private HashSet<string> Inhabited(Dictionary<string, (List<string> Needs, bool AnyOf)> nodes)
    {
        bool Trivial(string need) => !nodes.ContainsKey(need) || _enums.Contains(need);
        var pending = new Dictionary<string, int>(StringComparer.Ordinal);
        var reverse = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var inhabited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var pair in nodes)
        {
            var needs = pair.Value.Needs;
            pending[pair.Key] = pair.Value.AnyOf
                ? (needs.Count == 0 || needs.Any(Trivial) ? 0 : 1)
                : needs.Count(n => !Trivial(n));
            foreach (var need in needs.Where(n => !Trivial(n)))
            {
                if (!reverse.TryGetValue(need, out var list))
                {
                    reverse[need] = list = [];
                }

                list.Add(pair.Key);
            }

            if (pending[pair.Key] == 0 && inhabited.Add(pair.Key))
            {
                queue.Enqueue(pair.Key);
            }
        }

        while (queue.Count > 0)
        {
            var done = queue.Dequeue();
            if (!reverse.TryGetValue(done, out var dependents))
            {
                continue;
            }

            foreach (var dependent in dependents)
            {
                if (!inhabited.Contains(dependent) && --pending[dependent] == 0)
                {
                    inhabited.Add(dependent);
                    queue.Enqueue(dependent);
                }
            }
        }

        return inhabited;
    }
}
