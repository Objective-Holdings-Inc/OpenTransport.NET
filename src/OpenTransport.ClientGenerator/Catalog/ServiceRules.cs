// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using OpenTransport.ClientGenerator.Json;

namespace OpenTransport.ClientGenerator.Catalog;

/// <summary>
/// The rules of spec/catalog.md sections 7 and 8: paths, shapes, transports, parameters, mounts and record
/// hubs, over the services of a schema-valid catalog.
/// </summary>
internal sealed partial class ServiceRules
{
    private static readonly string[][] TransportSets =
    [
        ["rest"],
        ["rest", "websocket", "webtransport"],
        ["websocket", "webtransport"],
    ];

    private readonly JsonValue _catalog;
    private readonly TypeRules _types;
    private bool _namespaced => _types.Namespaced;
    private readonly List<Finding> _findings;
    private readonly Dictionary<string, string> _composedPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _foldedPaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _noParameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _mounts = new(StringComparer.Ordinal);

    // The folded routes of the mounts seen so far (a mount and the mount with "-ws"), with the first mount that has each.
    private readonly Dictionary<string, string> _mountRoutes = new(StringComparer.Ordinal);
    private readonly List<(string Name, string Path)> _clientNames = [];
    private readonly HashSet<string> _serviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedRoutes = new(StringComparer.Ordinal);

    // The lengths of the reserved routes, so that a path is probed only at the '/' that ends a prefix of such a length.
    private readonly HashSet<int> _reservedLengths = [];
    private readonly Dictionary<string, string> _hubRoots = new(StringComparer.Ordinal);

    /// <summary>OT-CAT-095: the field that a generated Dart client holds, which an operation method must not hide.</summary>
    private const string SESSION_MEMBER = "session";

    /// <summary>OT-CAT-095: the method of a generated client of a hub with a push that opens the client channel.</summary>
    private const string OPEN_CHANNEL_OPERATION = "OpenClientChannel";

    /// <summary>
    /// OT-CAT-095: the parameters that every generated method of an operation adds to its path parameters: the request
    /// body, the cancellation token, the call of a server stub, and the session field that every client method calls.
    /// </summary>
    private static readonly HashSet<string> GeneratedParameters = new(StringComparer.Ordinal)
    {
        "request",
        "cancellationToken",
        "call",
        SESSION_MEMBER,
    };

    /// <summary>Creates the rules over the services of a catalog.</summary>
    public ServiceRules(JsonValue catalog, TypeRules types, List<Finding> findings)
    {
        _catalog = catalog;
        _types = types;
        _findings = findings;
    }

    /// <summary>Runs every service rule.</summary>
    public void Run()
    {
        var services = _catalog.Get("services")!.Items;
        foreach (var service in services)
        {
            foreach (var hub in service.Get("hubs")!.Items)
            {
                var reserved = RouteKey.Fold(
                    ServiceModel.Join(
                        service.Get("pattern")?.Text,
                        hub.Get("pattern")!.Text,
                        "client"
                    )
                );
                _reservedRoutes.Add(reserved);
                _reservedLengths.Add(reserved.Length);
            }
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < services.Count; i++)
        {
            var service = services[i];
            var path = "/services/" + Ordinal(i);
            var id = service.Get("id")!.Text;
            if (!ids.TryAdd(id, path))
            {
                Add(
                    "duplicate-service-id",
                    path + "/id",
                    $"the service id '{id}' is already used at {ids[id]}"
                );
            }

            CheckService(service, path);
        }

        CheckMountsAgainstPaths();
        CheckGeneratedNames();
    }

    /// <summary>A mount, or the mount plus -ws, must not be a REST path (OT-CAT-070).</summary>
    private void CheckMountsAgainstPaths()
    {
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (route, owner) in _composedPaths)
        {
            folded.TryAdd(RouteKey.Fold(route), owner);
        }
        foreach (var (mount, path) in _mounts)
        {
            foreach (var route in new[] { mount, mount + "-ws" })
            {
                if (folded.TryGetValue(RouteKey.Fold(route), out var restPath))
                {
                    Add(
                        "duplicate-mount",
                        path + "/mount",
                        $"the route '{Shown(route)}' of the session at '{Shown(mount)}' is also the REST path of {restPath}, compared without regard to case (OT-CAT-070)"
                    );
                }
            }
        }
    }

    /// <summary>The names generators derive (section 10) share one namespace with the type names (OT-CAT-091).</summary>
    private void CheckGeneratedNames()
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in _types.DeclaredSimpleNames)
        {
            seen.TryAdd(name.ToLowerInvariant(), $"the type '{name}'");
        }

        foreach (var (name, path) in _clientNames)
        {
            if (!seen.TryAdd(name.ToLowerInvariant(), $"the client generated at {path}"))
            {
                Add(
                    "generated-name-collision",
                    path,
                    $"the generated client name '{name}' is already the name (in any case) of {seen[name.ToLowerInvariant()]} (OT-CAT-091)"
                );
            }
        }
    }

    private static string Ordinal(int index) => index.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(
        @"^([A-Za-z0-9][A-Za-z0-9._-]*|\{[a-z][A-Za-z0-9]*\})(/([A-Za-z0-9][A-Za-z0-9._-]*|\{[a-z][A-Za-z0-9]*\}))*\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex PathPattern();

    [GeneratedRegex(
        @"^\.?[A-Za-z0-9][A-Za-z0-9._-]*(/\.?[A-Za-z0-9][A-Za-z0-9._-]*)*\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex MountPattern();

    private void Add(string code, string path, string message) =>
        _findings.Add(new Finding(code, path, message));

    private void CheckService(JsonValue service, string path)
    {
        var id = service.Get("id")!.Text;
        var servicePattern = service.Get("pattern")?.Text;
        if (servicePattern is not null && !PathPattern().IsMatch(servicePattern))
        {
            Add(
                "invalid-pattern",
                path + "/pattern",
                $"'{Shown(servicePattern)}' is not a path pattern (OT-CAT-070)"
            );
        }

        var mount = service.Get("mount")?.Text;
        if (mount is not null && !MountPattern().IsMatch(mount))
        {
            Add(
                "invalid-pattern",
                path + "/mount",
                $"'{Shown(mount)}' is not a relative path of literal segments with no leading or trailing '/' (OT-CAT-070)"
            );
        }

        if (mount is not null)
        {
            foreach (var route in new[] { mount, mount + "-ws" })
            {
                if (
                    _mountRoutes.TryGetValue(RouteKey.Fold(route), out var otherMount)
                    && _mounts[otherMount] != path
                )
                {
                    Add(
                        "duplicate-mount",
                        path + "/mount",
                        $"the mount '{Shown(mount)}' collides with the mount '{Shown(otherMount)}' of {_mounts[otherMount]} on the route '{Shown(route)}', compared without regard to case: the server cannot route two services to one endpoint (OT-CAT-070)"
                    );
                    break;
                }
            }

            if (_mounts.TryAdd(mount, path))
            {
                _mountRoutes.TryAdd(RouteKey.Fold(mount), mount);
                _mountRoutes.TryAdd(RouteKey.Fold(mount + "-ws"), mount);
            }
        }

        if (_serviceIds.Add(id))
        {
            var pascal = ServiceModel.Pascal(id);
            _clientNames.Add((pascal + "Client", path + "/id"));
            _clientNames.Add((pascal + "Catalog", path + "/id"));
            _clientNames.Add((pascal + "Dispatcher", path + "/id"));
            _clientNames.Add((pascal + "Bindings", path + "/id"));
            _clientNames.Add((pascal + "Service", path + "/id"));
        }
        CheckRolesOrder(service, path);
        var sessionOperations = 0;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var operations = service.Get("operations")!.Items;
        for (var j = 0; j < operations.Count; j++)
        {
            CheckStatedRoles(operations[j], $"{path}/operations/{Ordinal(j)}", service);
            sessionOperations += CheckOperation(
                operations[j],
                $"{path}/operations/{Ordinal(j)}",
                servicePattern,
                null,
                inHub: false,
                names,
                ServiceModel.Pascal(id) + "Client",
                recordHub: false
            );
        }

        var hubIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var hubs = service.Get("hubs")!.Items;
        for (var h = 0; h < hubs.Count; h++)
        {
            var hub = hubs[h];
            var hubPath = $"{path}/hubs/{Ordinal(h)}";
            var hubId = hub.Get("id")!.Text;
            if (hubIds.TryAdd(hubId, hubPath))
            {
                var hubPascal = ServiceModel.Pascal(hubId);
                _clientNames.Add((hubPascal + "HubClient", hubPath + "/id"));
                _clientNames.Add((hubPascal + "Hub", hubPath + "/id"));
                if (hub.Get("record") is not null)
                {
                    _clientNames.Add((hubPascal + "RecordHub", hubPath + "/id"));
                    _clientNames.Add((hubPascal + "RecordHandle", hubPath + "/id"));
                }
            }
            else
            {
                Add(
                    "duplicate-hub-id",
                    hubPath + "/id",
                    $"the hub id '{hubId}' is already used at {hubIds[hubId]}"
                );
            }

            var hubPattern = hub.Get("pattern")!.Text;
            if (
                _reservedRoutes.Contains(
                    RouteKey.Fold(ServiceModel.Join(servicePattern, hubPattern))
                )
            )
            {
                Add(
                    "reserved-pattern",
                    hubPath + "/pattern",
                    $"the hub root '{ServiceModel.Join(servicePattern, hubPattern)}' is the route of the client channel of another hub, which is reserved (OT-CAT-061)"
                );
            }

            if (!PathPattern().IsMatch(hubPattern))
            {
                Add(
                    "invalid-pattern",
                    hubPath + "/pattern",
                    $"'{Shown(hubPattern)}' is not a path pattern (OT-CAT-070)"
                );
            }
            else if (
                !_hubRoots.TryAdd(
                    RouteKey.Fold(ServiceModel.Join(servicePattern, hubPattern)),
                    hubPath
                )
            )
            {
                var root = ServiceModel.Join(servicePattern, hubPattern);
                Add(
                    "duplicate-path",
                    hubPath + "/pattern",
                    $"the hub root '{root}' is the root of {_hubRoots[RouteKey.Fold(root)]}, compared as a route template and without regard to case: a hub has one root, its identity (OT-CAT-070)"
                );
            }

            CheckRolesOrder(hub, hubPath);
            CheckAnonymousHub(hub, service, hubPath, hubId);
            CheckStatedChannelRoles(hub, service, hubPath, hubId);
            var hubNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var hubOperations = hub.Get("operations")!.Items;
            for (var j = 0; j < hubOperations.Count; j++)
            {
                if (hub.Get("security") is null)
                {
                    CheckStatedRoles(
                        hubOperations[j],
                        $"{hubPath}/operations/{Ordinal(j)}",
                        service
                    );
                }

                sessionOperations += CheckOperation(
                    hubOperations[j],
                    $"{hubPath}/operations/{Ordinal(j)}",
                    servicePattern,
                    hubPattern,
                    inHub: true,
                    hubNames,
                    ServiceModel.Pascal(hubId) + "HubClient",
                    recordHub: hub.Get("record") is not null
                );
            }

            CheckHubClientNames(hubOperations, hubPath);
            var record = hub.Get("record");
            if (record is not null)
            {
                CheckRecord(hub, record, hubPath);
            }
        }

        if (sessionOperations > 0 && mount is null)
        {
            Add(
                "mount-required",
                path,
                $"service '{id}' has {sessionOperations} operation(s) on the session transports and declares no mount (OT-CAT-061)"
            );
        }
    }

    /// <summary>Checks one operation and returns 1 when it is served on the session transports, else 0.</summary>
    private int CheckOperation(
        JsonValue operation,
        string path,
        string? servicePattern,
        string? hubPattern,
        bool inHub,
        Dictionary<string, string> names,
        string clientName,
        bool recordHub
    )
    {
        var name = operation.Get("name")!.Text;
        if (names.TryGetValue(name.ToLowerInvariant(), out var sameName))
        {
            Add(
                sameName == name ? "duplicate-operation-name" : "name-case-collision",
                path + "/name",
                sameName == name
                    ? $"the operation name '{name}' is used twice in one scope"
                    : $"the operation name '{name}' differs from '{sameName}' only in case: both would be one method name in generated code (OT-CAT-010)"
            );
        }
        else
        {
            names[name.ToLowerInvariant()] = name;
        }

        CheckOperationName(name, path + "/name", clientName);
        var pattern = operation.Get("pattern")!.Text;
        if (pattern.Length > 0 && !PathPattern().IsMatch(pattern))
        {
            Add(
                "invalid-pattern",
                path + "/pattern",
                $"'{Shown(pattern)}' is not a path pattern (OT-CAT-070)"
            );
        }

        var composed = string.Join(
            '/',
            new[] { servicePattern, hubPattern, pattern }.Where(s => !string.IsNullOrEmpty(s))
        );
        CheckComposedPath(composed, path);
        if (!inHub && operation.Get("shape")!.Text == "push")
        {
            Add(
                "push-outside-hub",
                path + "/shape",
                $"'{name}' is a push operation of a service: a push travels on the client channel of a hub, so it is declared in a hub (OT-CAT-061)"
            );
        }

        CheckRolesOrder(operation, path);
        CheckAnonymous(operation, path, recordHub);
        CheckParameters(operation, path, composed);
        CheckFrames(operation, path);
        CheckProblemsOrder(operation.Get("problems")!.Items, path + "/problems");
        return CheckTransports(operation, path, inHub, name) ? 1 : 0;
    }

    /// <summary>OT-CAT-063: the statuses of <c>problems</c> are unique, so a set, and ascending.</summary>
    private void CheckProblemsOrder(IReadOnlyList<JsonValue> problems, string path)
    {
        for (var k = 1; k < problems.Count; k++)
        {
            if (problems[k].Integer < problems[k - 1].Integer)
            {
                Add(
                    "problems-order",
                    path,
                    $"the statuses {problems[k - 1].Integer} and {problems[k].Integer} are not in ascending order: the array is a set and has one form (OT-CAT-063)"
                );
                return;
            }
        }
    }

    /// <summary>OT-CAT-122: when <c>roles</c> is an array on a service, a hub, or an operation, the names are unique and ascending by their UTF-8 bytes.</summary>
    private void CheckRolesOrder(JsonValue owner, string path)
    {
        if (owner.Get("security")?.Get("roles") is not { Kind: JsonValueKind.Array } roles)
        {
            return;
        }

        var items = roles.Items;
        for (var k = 1; k < items.Count; k++)
        {
            if (string.CompareOrdinal(items[k].Text, items[k - 1].Text) < 0)
            {
                Add(
                    "roles-order",
                    path + "/security/roles",
                    $"the roles '{items[k - 1].Text}' and '{items[k].Text}' are not in ascending order of their UTF-8 bytes: the array is a set and has one form (OT-CAT-122)"
                );
                return;
            }
        }
    }

    /// <summary>True when the element carries <c>security: { "roles": null }</c>; an absent <c>security</c> is not null, it inherits.</summary>
    private static bool HasNullRoles(JsonValue element) =>
        element.Get("security")?.Get("roles") is { Kind: JsonValueKind.Null };

    /// <summary>OT-CAT-121: in format 1.1, an operation with no <c>security</c> needs one on its hub or service.</summary>
    private void CheckStatedRoles(JsonValue operation, string path, JsonValue service)
    {
        if (_namespaced && operation.Get("security") is null && service.Get("security") is null)
        {
            Add(
                "roles-missing",
                path,
                "no roles are stated on the operation, its hub or its service: state an array, or null for anonymous (OT-CAT-121)"
            );
        }
    }

    /// <summary>OT-CAT-121: in format 1.1, the client channel of a hub needs roles stated on the hub or its service.</summary>
    private void CheckStatedChannelRoles(JsonValue hub, JsonValue service, string path, string id)
    {
        if (
            _namespaced
            && hub.Get("security") is null
            && service.Get("security") is null
            && hub.Get("operations")!.Items.Any(o => o.Get("shape")!.Text == "push")
        )
        {
            Add(
                "roles-missing",
                path,
                $"the hub '{id}' declares a push operation and states no roles for its client channel, and neither does its service (OT-CAT-121)"
            );
        }
    }

    /// <summary>
    /// OT-CAT-120: a hub whose effective <c>security.roles</c> is <c>null</c>, its own or its service's (format 1.1, the
    /// schema refuses both in 1.0), makes the operations that inherit it anonymous, so it holds no push and is no record hub.
    /// </summary>
    private void CheckAnonymousHub(JsonValue hub, JsonValue service, string path, string id)
    {
        var own = HasNullRoles(hub);
        if (!own && !(hub.Get("security") is null && HasNullRoles(service)))
        {
            return;
        }

        var marker = own ? path + "/security/roles" : path;
        if (hub.Get("operations")!.Items.Any(o => o.Get("shape")!.Text == "push"))
        {
            Add(
                "anonymous-on-push",
                marker,
                $"the hub '{id}' declares a push operation: its client channel takes the roles of the hub and is never anonymous (OT-CAT-120)"
            );
        }

        if (hub.Get("record") is not null)
        {
            Add(
                "anonymous-on-record",
                marker,
                $"the hub '{id}' is a record hub: every read and write of a record is judged against the principal of the session, which an anonymous caller has none of (OT-CAT-120)"
            );
        }
    }

    /// <summary>OT-CAT-120: <c>security.roles: null</c> marks an operation anonymous and is never on a push or a record hub.</summary>
    private void CheckAnonymous(JsonValue operation, string path, bool recordHub)
    {
        if (!HasNullRoles(operation))
        {
            return;
        }

        var marker = path + "/security/roles";
        if (operation.Get("shape")!.Text == "push")
        {
            Add(
                "anonymous-on-push",
                marker,
                "a push is called by the server on the client channel of its hub, which is never anonymous (OT-CAT-120)"
            );
        }

        if (recordHub)
        {
            Add(
                "anonymous-on-record",
                marker,
                "the operations of a record hub judge the principal of the session, which an anonymous caller has none of (OT-CAT-120)"
            );
        }
    }

    /// <summary>
    /// True when the folded route is a reserved route or below one: the route, or a prefix of it that ends before a '/'. Only the
    /// prefixes of a length a reserved route has are looked up, and without building a string.
    /// </summary>
    private bool IsReservedRoute(string folded)
    {
        if (_reservedRoutes.Count == 0)
        {
            return false;
        }

        var routes = _reservedRoutes.GetAlternateLookup<ReadOnlySpan<char>>();
        var span = folded.AsSpan();
        if (routes.Contains(span))
        {
            return true;
        }

        foreach (var length in _reservedLengths)
        {
            if (length < folded.Length && folded[length] == '/' && routes.Contains(span[..length]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>OT-CAT-070: routes are compared as templates, ordinally, and a path that differs only in case is refused.</summary>
    private void CheckComposedPath(string composed, string path)
    {
        var template = RouteKey.Normalize(composed);
        var folded = RouteKey.Fold(composed);
        if (IsReservedRoute(folded))
        {
            Add(
                "reserved-pattern",
                path + "/pattern",
                $"the composed path '{Shown(composed)}' is the route of a hub's client channel or below it: the channel is protocol and a server-to-client call is a push operation, compared without regard to case (OT-CAT-061)"
            );
        }

        if (!_composedPaths.TryAdd(template, path))
        {
            Add(
                "duplicate-path",
                path + "/pattern",
                $"the composed path '{Shown(composed)}' is the route '{Shown(template)}' of {_composedPaths[template]}: parameter names do not tell routes apart (OT-CAT-070)"
            );
        }
        else if (!_foldedPaths.TryAdd(folded, template))
        {
            Add(
                "path-case-collision",
                path + "/pattern",
                $"the composed path '{Shown(composed)}' differs from the route '{Shown(_foldedPaths[folded])}' only in case: matching is ordinal, but a server that folds case would take them for one route (OT-CAT-070)"
            );
        }
    }

    /// <summary>OT-CAT-092 and 093: an operation name becomes a method of the generated client.</summary>
    private void CheckOperationName(string name, string path, string clientName)
    {
        var lowered = char.ToLowerInvariant(name[0]) + name[1..];
        if (!_namespaced && ReservedNames.DartReservedWords.Contains(lowered))
        {
            Add(
                "reserved-word",
                path,
                $"the operation name '{name}' is, with its first letter lowered, a reserved word of Dart: the generated method would not compile (OT-CAT-093)"
            );
        }
        else if (!_namespaced && ReservedNames.DartCoreTypeIdentifiers.Contains(lowered))
        {
            Add(
                "reserved-word",
                path,
                $"the operation name '{name}' is, with its first letter lowered, the name of a core type of Dart, which a method of that name hides inside the generated client (OT-CAT-093)"
            );
        }
        else if (ReservedNames.ReservedMemberNames.Contains(lowered))
        {
            Add(
                "reserved-member-name",
                path,
                $"the operation name '{name}' is a member that C# or Dart defines on every object: the generated client method would clash with it (OT-CAT-092)"
            );
        }
        else if (name == clientName)
        {
            Add(
                "member-named-as-its-type",
                path,
                $"the operation name '{name}' is the name of its generated client: a C# method cannot have the name of its class (CS0542) (OT-CAT-092)"
            );
        }
        else if (lowered == SESSION_MEMBER)
        {
            Add(
                "generated-name-collision",
                path,
                $"the operation name '{name}' is, with its first letter lowered, the field '{SESSION_MEMBER}' that a generated Dart client holds (OT-CAT-095)"
            );
        }
    }

    /// <summary>
    /// OT-CAT-095: the client of a hub that has a <c>push</c> operation adds the method that opens the client channel, and
    /// an operation of the hub must not have its name.
    /// </summary>
    private void CheckHubClientNames(IReadOnlyList<JsonValue> operations, string hubPath)
    {
        if (!operations.Any(o => o.Get("shape")!.Text == "push"))
        {
            return;
        }

        for (var j = 0; j < operations.Count; j++)
        {
            var operation = operations[j];
            if (
                operation.Get("shape")!.Text != "push"
                && operation.Get("name")!.Text == OPEN_CHANNEL_OPERATION
            )
            {
                Add(
                    "generated-name-collision",
                    $"{hubPath}/operations/{Ordinal(j)}/name",
                    $"the operation name '{OPEN_CHANNEL_OPERATION}' is the method that a generated client of a hub with a push opens the client channel with (OT-CAT-095)"
                );
            }
        }
    }

    private void CheckParameters(JsonValue operation, string path, string composed)
    {
        var braces = RouteKey.Names(composed).ToList();
        var parameters = operation.Get("parameters")!.Items;
        var names = parameters.Select(p => p.Get("name")!.Text).ToList();
        if (braces.Distinct(StringComparer.Ordinal).Count() != braces.Count)
        {
            Add(
                "duplicate-path-parameter",
                path + "/parameters",
                $"the path '{composed}' names a parameter twice: a generated method would have two parameters of one name (OT-CAT-062)"
            );
        }
        else if (!braces.SequenceEqual(names, StringComparer.Ordinal))
        {
            Add(
                "path-parameter-mismatch",
                path + "/parameters",
                $"the path '{composed}' has the braces [{string.Join(", ", braces)}] and the parameters are [{string.Join(", ", names)}]: they must match in order (OT-CAT-062)"
            );
        }

        var isFileUpload = operation.Get("shape")!.Text == "file-upload";
        for (var k = 0; k < parameters.Count; k++)
        {
            if (
                GeneratedParameters.Contains(names[k])
                || (isFileUpload && names[k] is "file" or "files")
            )
            {
                Add(
                    "reserved-parameter-name",
                    $"{path}/parameters/{Ordinal(k)}/name",
                    $"the path parameter '{names[k]}' is a parameter that every generated method of an operation adds itself: the method would have two parameters of one name (OT-CAT-095)"
                );
            }
            else if (!_namespaced && ReservedNames.DartReservedWords.Contains(names[k]))
            {
                Add(
                    "reserved-word",
                    $"{path}/parameters/{Ordinal(k)}/name",
                    $"the path parameter '{names[k]}' is a reserved word of Dart (OT-CAT-093)"
                );
            }
            else if (!_namespaced && ReservedNames.DartCoreTypeIdentifiers.Contains(names[k]))
            {
                Add(
                    "reserved-word",
                    $"{path}/parameters/{Ordinal(k)}/name",
                    $"the path parameter '{names[k]}' has the name of a core type of Dart, which a parameter of that name hides inside the generated method (OT-CAT-093)"
                );
            }

            var typePath = $"{path}/parameters/{Ordinal(k)}/type";
            var expression = _types.CheckExpression(
                parameters[k].Get("type")!.Text,
                typePath,
                _noParameters
            );
            if (expression is null)
            {
                continue;
            }

            var allowed = expression switch
            {
                KindExpr kind => TypeExpressions.PathKinds.Contains(kind.Kind),
                NamedExpr { Args.Count: 0 } named => _types.IsEnum(named.Name),
                _ => false,
            };
            if (!allowed)
            {
                Add(
                    "invalid-parameter-type",
                    typePath,
                    $"'{expression.Text}' has no canonical text in a URL path: use an integer kind, boolean, string, uuid, date, time, datetime or an enum (OT-CAT-062)"
                );
            }
        }
    }

    private void CheckFrames(JsonValue operation, string path)
    {
        var shape = operation.Get("shape")!.Text;
        var method = operation.Get("method")?.Text;
        var request = operation.Get("request")?.Text;
        var unary = shape == "unary";
        var isFileDownload = shape == "file-download";
        var isFileUpload = shape == "file-upload";
        var rest = operation.Get("transports")!.Items.Any(t => t.Text == "rest");
        if (rest && method is null)
        {
            Add(
                "invalid-method",
                path,
                "an operation that lists rest has the HTTP method of its route (OT-CAT-060)"
            );
        }
        else if (!rest && method is not null)
        {
            Add(
                "invalid-method",
                path + "/method",
                $"'{method}' is the HTTP method of a REST route, and the operation lists no rest, so it has none: one operation has one spelling (OT-CAT-060)"
            );
        }

        if (rest && shape is "server-stream" or "client-stream" && method is "GET" or "DELETE")
        {
            Add(
                "invalid-method",
                path + "/method",
                $"a {shape} operation listed on rest carries a request, and {method} has no body: it uses POST or PATCH (OT-CAT-060)"
            );
        }

        if (rest && unary && method is "GET" or "DELETE" && request is not null)
        {
            Add(
                "request-not-allowed",
                path + "/request",
                $"a unary {method} has no body, so it has no request (OT-CAT-060)"
            );
        }

        if (shape == "push" && request is not null)
        {
            Add(
                "request-not-allowed",
                path + "/request",
                "a push has no request: the server sends the response and the client sends nothing per call (OT-CAT-060)"
            );
        }

        if (rest && isFileDownload && method is not ("GET" or "POST"))
        {
            Add(
                "invalid-method",
                path + "/method",
                "a file-download listed on rest uses GET or POST (OT-CAT-065)"
            );
        }

        if (rest && isFileUpload && method != "POST")
        {
            Add(
                "invalid-method",
                path + "/method",
                "a file-upload listed on rest uses POST (OT-CAT-066)"
            );
        }

        if (rest && isFileDownload && method == "GET" && request is not null)
        {
            Add(
                "request-not-allowed",
                path + "/request",
                "a GET file-download has no request (OT-CAT-065)"
            );
        }

        if (rest && isFileDownload && method == "POST" && request is null)
        {
            Add("request-required", path, "a POST file-download requires a request (OT-CAT-065)");
        }

        if (
            request is null
            && shape is not ("push" or "file-download" or "file-upload")
            && (!unary || (rest && method is "POST" or "PATCH"))
        )
        {
            Add(
                "request-required",
                path,
                unary
                    ? $"a unary {method} needs a request body type (OT-CAT-060)"
                    : $"a {shape} operation needs the frame type the client sends (OT-CAT-060)"
            );
        }

        if (operation.Get("file") is { Kind: JsonValueKind.Object } fileObj)
        {
            CheckFileSpec(fileObj, path + "/file", isFileDownload);
        }

        if (request is not null)
        {
            CheckNotNullable(
                _types.CheckExpression(request, path + "/request", _noParameters),
                path + "/request"
            );
        }

        if (operation.Get("response") is { Kind: JsonValueKind.String } response)
        {
            CheckNotNullable(
                _types.CheckExpression(response.Text, path + "/response", _noParameters),
                path + "/response"
            );
        }
    }

    /// <summary>Validates <c>file</c> rules OT-CAT-067 and OT-CAT-068.</summary>
    private void CheckFileSpec(JsonValue file, string path, bool isDownload)
    {
        if (file.Get("mediaTypes") is { Kind: JsonValueKind.Array } mediaTypes)
        {
            var items = mediaTypes.Items;
            for (var i = 1; i < items.Count; i++)
            {
                if (
                    items[i - 1].Kind == JsonValueKind.String
                    && items[i].Kind == JsonValueKind.String
                    && string.CompareOrdinal(items[i - 1].Text, items[i].Text) > 0
                )
                {
                    Add(
                        "media-types-order",
                        path + "/mediaTypes",
                        "mediaTypes must be in ascending order of their UTF-8 bytes (OT-CAT-067)"
                    );
                    break;
                }
            }

            if (isDownload)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (
                        items[i].Kind == JsonValueKind.String
                        && CatalogShape.IsActiveMediaType(items[i].Text)
                    )
                    {
                        Add(
                            "active-media-type",
                            $"{path}/mediaTypes/{Ordinal(i)}",
                            $"'{items[i].Text}' is an active media type forbidden on file-download (OT-CAT-067)"
                        );
                    }
                }
            }
        }

        if (isDownload)
        {
            return;
        }

        if (
            file.Get("maxFileBytes") is { Kind: JsonValueKind.Integer } maxFile
            && file.Get("maxTotalBytes") is { Kind: JsonValueKind.Integer } maxTotal
            && maxTotal.Integer < maxFile.Integer
        )
        {
            Add(
                "file-limit-range",
                path + "/maxTotalBytes",
                "maxTotalBytes must not be below maxFileBytes (OT-CAT-068)"
            );
        }

        var minFiles = file.Get("minFiles") is { Kind: JsonValueKind.Integer } min
            ? min.Integer
            : 1;
        var maxFiles = file.Get("maxFiles") is { Kind: JsonValueKind.Integer } max
            ? max.Integer
            : 1;
        if (maxFiles < minFiles)
        {
            Add("file-count-range", path, "maxFiles must not be below minFiles (OT-CAT-068)");
        }
    }

    /// <summary>A pattern as a message shows it: a pattern is up to 8,192 code points, and a message never more than 64 characters of it.</summary>
    private static string Shown(string pattern)
    {
        if (pattern.Length <= 64)
        {
            return pattern;
        }

        // never between the two halves of a surrogate pair
        var length = char.IsHighSurrogate(pattern[63]) ? 63 : 64;
        return pattern[..length] + "...";
    }

    /// <summary>OT-CAT-064: the body of an operation and the frame of a stream is never null.</summary>
    private void CheckNotNullable(TypeExpr? expression, string path)
    {
        if (expression is NullableExpr)
        {
            Add(
                "nullable-operation-type",
                path,
                $"'{expression.Text}' is a nullable: the request and the response of an operation, and the frames of a stream, are never null (OT-CAT-064)"
            );
        }
    }

    private bool CheckTransports(JsonValue operation, string path, bool inHub, string name)
    {
        var shape = operation.Get("shape")!.Text;
        var transports = operation.Get("transports")!.Items.Select(t => t.Text).ToArray();
        var text = $"[{string.Join(", ", transports)}]";
        var session = transports.Contains("websocket", StringComparer.Ordinal);
        if (!TransportSets.Any(set => set.SequenceEqual(transports, StringComparer.Ordinal)))
        {
            Add(
                "invalid-transports",
                path + "/transports",
                $"'{name}' lists {text}: the list is [rest], [rest, websocket, webtransport] or [websocket, webtransport], in this order (OT-CAT-061)"
            );
            return session;
        }

        var rest = transports.Contains("rest", StringComparer.Ordinal);
        if (shape is "duplex" or "push")
        {
            if (rest || !session)
            {
                Add(
                    "invalid-transports",
                    path + "/transports",
                    $"'{name}' is a {shape} operation: it is served on the session pair only and is not projected to REST, it lists {text} (OT-CAT-061)"
                );
            }
        }
        else if (!rest && !inHub)
        {
            Add(
                "invalid-transports",
                path + "/transports",
                $"'{name}' is a {shape} operation outside a hub: every client-initiated non-duplex operation outside a hub is also exposed as REST (design lock D1), it lists {text} (OT-CAT-061)"
            );
        }

        if (inHub && !session)
        {
            Add(
                "invalid-transports",
                path + "/transports",
                $"'{name}' is in a hub: a hub lives for its session connection, so its operations are on the session pair, it lists {text} (OT-CAT-061)"
            );
        }

        return session;
    }

    private void CheckRecord(JsonValue hub, JsonValue record, string hubPath)
    {
        var typeName = record.Get("type")!.Text;
        var patchName = record.Get("patch")!.Text;
        var recordType = _types.FindObject(typeName);
        if (recordType is null)
        {
            Add(
                "unknown-type",
                hubPath + "/record/type",
                $"the record type '{typeName}' is not a declared object type"
            );
        }
        else if (recordType.Abstract || recordType.Parameters.Count > 0)
        {
            Add(
                "invalid-record-type",
                hubPath + "/record/type",
                $"the record type '{typeName}' must be a concrete, non-generic object type (OT-CAT-080)"
            );
        }
        else if (LacksUuidId(recordType))
        {
            Add(
                "invalid-record-type",
                hubPath + "/record/type",
                $"the root ancestor of the record type '{typeName}' declares no member 'id' of type uuid (OT-CAT-080)"
            );
        }

        var patchType = _types.FindObject(patchName);
        if (patchType is null)
        {
            Add(
                "unknown-type",
                hubPath + "/record/patch",
                $"the patch type '{patchName}' is not a declared object type"
            );
        }
        else if (patchType.Abstract || patchType.Parameters.Count > 0)
        {
            Add(
                "invalid-record-type",
                hubPath + "/record/patch",
                $"the patch type '{patchName}' must be a concrete, non-generic object type (OT-CAT-080)"
            );
        }

        if (patchName == typeName)
        {
            Add(
                "invalid-record-type",
                hubPath + "/record/patch",
                $"the patch type '{patchName}' is the record type: a partial update is its own type, never a partly filled record (design lock D19, OT-CAT-080)"
            );
        }

        var operations = hub.Get("operations")!.Items;
        var openIndex = -1;
        for (var i = 0; i < operations.Count; i++)
        {
            if (
                operations[i].Get("name")!.Text == "Open"
                && operations[i].Get("shape")!.Text == "duplex"
            )
            {
                openIndex = i;
                break;
            }
        }

        if (openIndex >= 0)
        {
            CheckOpen(
                operations[openIndex],
                hubPath + "/operations/" + Ordinal(openIndex),
                typeName,
                patchName
            );
        }
        else
        {
            Add(
                "record-operation-missing",
                hubPath + "/operations",
                $"the record hub '{hub.Get("id")!.Text}' has no operation named Open of shape duplex (OT-CAT-080)"
            );
        }
    }

    /// <summary>True when the root of the record type is known and declares no member id of type uuid.</summary>
    private bool LacksUuidId(ObjectDecl recordType) =>
        _types.RootOf(recordType) is { } root
        && !root.Members.Any(m => m.Name == "id" && m.Type == "uuid");

    /// <summary>OT-CAT-080: Open takes one id parameter of type uuid, receives the patch and answers the record.</summary>
    private void CheckOpen(JsonValue open, string path, string typeName, string patchName)
    {
        var parameters = open.Get("parameters")!.Items;
        if (
            parameters.Count != 1
            || parameters[0].Get("name")!.Text != "id"
            || parameters[0].Get("type")!.Text != "uuid"
        )
        {
            Add(
                "invalid-record-operation",
                path + "/parameters",
                "Open takes exactly one path parameter, id of type uuid (OT-CAT-080)"
            );
        }

        if (!Carries(open.Get("request")?.Text, patchName))
        {
            Add(
                "invalid-record-operation",
                path + "/request",
                $"the request of Open is the patch type '{patchName}' or a union with a case of that type (design lock D19, OT-CAT-080)"
            );
        }

        if (!Carries(open.Get("response")?.Text, typeName))
        {
            Add(
                "invalid-record-operation",
                path + "/response",
                $"the response of Open is the record type '{typeName}' or a union with a case of that type (OT-CAT-080)"
            );
        }
    }

    /// <summary>True when the expression is the type, or a union with a case of the type.</summary>
    private bool Carries(string? expression, string typeName) =>
        expression == typeName
        || (expression is not null && _types.CaseTypes(expression).Contains(typeName));
}
