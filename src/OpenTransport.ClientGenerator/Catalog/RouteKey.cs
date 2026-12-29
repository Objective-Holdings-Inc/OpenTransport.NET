// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// The one normaliser every route comparison of the catalog goes through (OT-CAT-070): a route is compared as a
/// template, so every <c>{name}</c> is one placeholder (parameter names tell no routes apart), and, where a server
/// or proxy may fold case, without regard to ASCII case. Reserved routes, duplicate paths, case collisions and
/// mounts all use it, so a path parameter in a hub or service pattern cannot hide a collision.
/// </summary>
internal static partial class RouteKey
{
    /// <summary>The route with every <c>{name}</c> replaced by <c>{}</c>; literals keep their case.</summary>
    public static string Normalize(string route) => Parameter().Replace(route, "{}");

    /// <summary>The route as a template, folded to lower case.</summary>
    public static string Fold(string route) => Normalize(route).ToLowerInvariant();

    /// <summary>The names of the <c>{name}</c> parameters of a route, in order.</summary>
    public static System.Collections.Generic.IReadOnlyList<string> Names(string route) =>
        [.. Parameter().Matches(route).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"\{([a-z][A-Za-z0-9]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Parameter();
}
