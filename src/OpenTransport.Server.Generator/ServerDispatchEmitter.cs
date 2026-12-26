using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

/// <summary>
/// Emits the typed session catalog, dispatcher, record-hub adapters, push bodies and host helpers of one
/// compilation's services. No reflection; the consumer compilation is the only input.
/// </summary>
internal static partial class ServerDispatchEmitter
{
    private const string S = "global::OpenTransport.Session";
    private const string Ser = "global::OpenTransport.Serialization";
    private const string Gen = "global::OpenTransport.Serialization.Generated";
    private const string Sys = "global::System";
    private const string Tasks = "global::System.Threading.Tasks";
    private const string Threading = "global::System.Threading";
    private const string Coll = "global::System.Collections.Generic";
    private const string Buffers = "global::System.Buffers";
    private const string CancelAttr =
        "[global::System.Runtime.CompilerServices.EnumeratorCancellation]";
    private const string AsyncEnum = "global::System.Threading.Tasks.TaskAsyncEnumerableExtensions";
    private const string CallContextType = "OpenTransport.Session.CallContext";
    private const string CancellationTokenType = "System.Threading.CancellationToken";
    private const string RecordHandlerType = "OpenTransport.Session.IRecordHubHandler`2";
    private const string SessionBoundHubType = "OpenTransport.Session.IOpenTransportSessionBoundHub";

    internal static void Generate(
        SourceProductionContext output,
        Compilation compilation,
        IReadOnlyList<CatalogServiceInput> services,
        CatalogInfo? catalog
    )
    {
        var version = string.IsNullOrEmpty(catalog?.Version) ? "1.0" : catalog!.Version!;
        var callContext = compilation.GetTypeByMetadataName(CallContextType);
        var cancellationToken = compilation.GetTypeByMetadataName(CancellationTokenType);
        var recordHandler = compilation.GetTypeByMetadataName(RecordHandlerType);
        var sessionBoundHub = compilation.GetTypeByMetadataName(SessionBoundHubType);
        var di = new DiSymbols(compilation);
        foreach (var service in services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            foreach (
                var (hint, text) in ServiceFiles(
                    compilation,
                    service,
                    version,
                    callContext,
                    cancellationToken,
                    recordHandler,
                    sessionBoundHub,
                    di
                )
            )
            {
                output.AddSource(hint, text);
            }
        }
    }

    internal static void GenerateStandalonePushPartials(
        SourceProductionContext output,
        IReadOnlyList<ServerCatalogGenerator.StandalonePushHub> hubs
    )
    {
        var ordered = hubs.OrderBy(h => TypeName(h.HubType), StringComparer.Ordinal).ToList();
        var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var hub in ordered)
        {
            nameCounts.TryGetValue(hub.HubType.Name, out var count);
            nameCounts[hub.HubType.Name] = count + 1;
        }

        foreach (var hub in ordered)
        {
            var hint =
                nameCounts[hub.HubType.Name] == 1
                    ? hub.HubType.Name + ".Push.g.cs"
                    : CatalogPath.Pascal(hub.Id) + "_" + hub.HubType.Name + ".Push.g.cs";
            output.AddSource(hint, Wrap(NamespaceOf(hub.HubType), StandalonePushPartialText(hub)));
        }
    }

    private static IEnumerable<(string Hint, string Text)> ServiceFiles(
        Compilation compilation,
        CatalogServiceInput service,
        string version,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        INamedTypeSymbol? recordHandler,
        INamedTypeSymbol? sessionBoundHub,
        DiSymbols di
    )
    {
        var serviceType = service.Symbol as INamedTypeSymbol;
        if (serviceType is null)
        {
            yield break;
        }

        var ns = NamespaceOf(serviceType);
        var access =
            serviceType.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        var serviceName = CatalogPath.Pascal(service.Id);
        var catalogName = serviceName + "Catalog";
        var dispatcherName = serviceName + "Dispatcher";
        var bindingsName = serviceName + "Bindings";
        var sessionOps = SessionOperations(service).ToList();
        var restOps = RestOperations(service).ToList();
        var emitRest = di.RestHostOptions is not null && di.EndpointRouteBuilder is not null;
        if (sessionOps.Count == 0)
        {
            if (emitRest)
            {
                yield return (
                    serviceName + "Rest.g.cs",
                    Wrap(
                        ns,
                        RestText(
                            service,
                            serviceName,
                            access,
                            restOps,
                            callContext,
                            cancellationToken,
                            includeAdd: di.ServiceCollection is not null
                        )
                    )
                );
            }

            yield break;
        }

        var dispatchable = sessionOps
            .Where(o => o.Operation.Shape != "push" && !o.IsRecordOpen)
            .ToList();
        var hubNames = AllocateHubNames(service, dispatchable, di);
        yield return (
            catalogName + ".g.cs",
            Wrap(ns, CatalogText(service, catalogName, version, access, sessionOps))
        );
        yield return (
            dispatcherName + ".g.cs",
            Wrap(
                ns,
                DispatcherText(
                    service,
                    catalogName,
                    dispatcherName,
                    access,
                    dispatchable,
                    hubNames,
                    callContext,
                    cancellationToken,
                    di
                )
            )
        );

        var recordAdapters = new List<RecordAdapter>();
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (hub.Record is null || hub.Symbol is not INamedTypeSymbol hubType)
            {
                continue;
            }

            var iface = RecordHandlerInterface(hubType, recordHandler);
            if (iface is null)
            {
                continue;
            }

            var adapterName = CatalogPath.Pascal(hub.Id) + "RecordHub";
            var open = sessionOps.First(o => o.Hub == hub && o.IsRecordOpen);
            recordAdapters.Add(new RecordAdapter(hub, hubType, iface, adapterName, open.Constant));
            yield return (
                adapterName + ".g.cs",
                Wrap(ns, RecordHubText(catalogName, adapterName, access, hub, iface, open.Constant))
            );
        }

        var localPushCandidates = new List<(
            CatalogHubInput Hub,
            INamedTypeSymbol Type,
            List<CatalogOperationInput> Pushes
        )>();
        var boundPushHubs = new List<(CatalogHubInput Hub, INamedTypeSymbol Type)>();
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (hub.Symbol is not INamedTypeSymbol hubType)
            {
                continue;
            }

            var pushes = hub.Operations.Where(o => o.Shape == "push" && OnSession(o)).ToList();
            if (pushes.Count == 0)
            {
                continue;
            }

            if (IsPartialType(hubType, compilation))
            {
                localPushCandidates.Add((hub, hubType, pushes));
                boundPushHubs.Add((hub, hubType));
            }
            else if (
                !SymbolEqualityComparer.Default.Equals(
                    hubType.ContainingAssembly,
                    compilation.Assembly
                ) && ImplementsSessionBoundHub(hubType, sessionBoundHub)
            )
            {
                boundPushHubs.Add((hub, hubType));
            }
        }

        var localPushNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var candidate in localPushCandidates)
        {
            localPushNameCounts.TryGetValue(candidate.Type.Name, out var count);
            localPushNameCounts[candidate.Type.Name] = count + 1;
        }

        var qualifiedBindings = string.IsNullOrEmpty(ns)
            ? "global::" + bindingsName
            : "global::" + ns + "." + bindingsName;
        foreach (var (hub, hubType, pushes) in localPushCandidates)
        {
            var hint =
                localPushNameCounts[hubType.Name] == 1
                    ? hubType.Name + ".Push.g.cs"
                    : CatalogPath.Pascal(hub.Id) + "_" + hubType.Name + ".Push.g.cs";
            yield return (
                hint,
                Wrap(NamespaceOf(hubType), PushPartialText(qualifiedBindings, hub, hubType, pushes))
            );
        }

        yield return (
            bindingsName + ".g.cs",
            Wrap(
                ns,
                BindingsText(
                    service,
                    catalogName,
                    dispatcherName,
                    bindingsName,
                    access,
                    dispatchable,
                    restOps,
                    recordAdapters,
                    boundPushHubs,
                    hubNames,
                    di
                )
            )
        );
        if (emitRest)
        {
            yield return (
                serviceName + "Rest.g.cs",
                Wrap(
                    ns,
                    RestText(
                        service,
                        serviceName,
                        access,
                        restOps,
                        callContext,
                        cancellationToken,
                        includeAdd: false
                    )
                )
            );
        }
    }

    private static string Wrap(string? ns, string body)
    {
        var code = new CodeWriter();
        code.Line("// <auto-generated/>");
        code.Line("#nullable enable");
        code.Line();
        if (!string.IsNullOrEmpty(ns))
        {
            code.Open("namespace " + ns);
            foreach (var line in body.Split('\n'))
            {
                code.Line(line.TrimEnd('\r'));
            }

            code.Close();
        }
        else
        {
            foreach (var line in body.Split('\n'))
            {
                code.Line(line.TrimEnd('\r'));
            }
        }

        return code.ToString();
    }

    private static string? NamespaceOf(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;

    private static bool OnSession(CatalogOperationInput op) =>
        op.Transports.Contains("websocket", StringComparer.Ordinal);

    private static bool OnRest(CatalogOperationInput op) =>
        op.Transports.Contains("rest", StringComparer.Ordinal)
        && op.Method is "GET" or "POST" or "PATCH" or "DELETE"
        && op.Shape is "unary" or "server-stream" or "client-stream";

    private static IEnumerable<SessionOp> RestOperations(CatalogServiceInput service)
    {
        foreach (var op in service.Operations.Where(OnRest))
        {
            yield return new SessionOp(
                service,
                null,
                op,
                false,
                ConstName(null, op.Name),
                CatalogPath.Join(service.Pattern, op.Pattern)
            );
        }

        foreach (var hub in service.Hubs)
        {
            foreach (var op in hub.Operations.Where(OnRest))
            {
                yield return new SessionOp(
                    service,
                    hub,
                    op,
                    false,
                    ConstName(hub.Id, op.Name),
                    CatalogPath.Join(service.Pattern, hub.Pattern, op.Pattern)
                );
            }
        }
    }

    private static IEnumerable<SessionOp> SessionOperations(CatalogServiceInput service)
    {
        foreach (var op in service.Operations.Where(OnSession))
        {
            yield return new SessionOp(
                service,
                null,
                op,
                false,
                ConstName(null, op.Name),
                CatalogPath.Join(service.Pattern, op.Pattern)
            );
        }

        foreach (var hub in service.Hubs)
        {
            foreach (var op in hub.Operations.Where(OnSession))
            {
                var recordOpen =
                    hub.Record is not null && op.Name == "Open" && op.Shape == "duplex";
                yield return new SessionOp(
                    service,
                    hub,
                    op,
                    recordOpen,
                    ConstName(hub.Id, op.Name),
                    CatalogPath.Join(service.Pattern, hub.Pattern, op.Pattern)
                );
            }
        }
    }

    private static string ConstName(string? hubId, string operation) =>
        hubId is null ? "Op_" + operation : "Op_" + CatalogPath.Pascal(hubId) + "_" + operation;

    private static string HubPathConst(string hubId) => "HubPath_" + CatalogPath.Pascal(hubId);

    private static string HubClientConst(string hubId) => "HubClient_" + CatalogPath.Pascal(hubId);

    private static string PushMethodName(string hubId, string operation) =>
        "Push_" + CatalogPath.Pascal(hubId) + "_" + Ident(operation) + "Async";

    private static string ClientReadyMethodName(string hubId) =>
        "WhenClientReady_" + CatalogPath.Pascal(hubId) + "Async";

    private static bool HubHasPush(CatalogHubInput hub) =>
        hub.Operations.Any(o => o.Shape == "push" && OnSession(o));

    private static string CatalogText(
        CatalogServiceInput service,
        string catalogName,
        string version,
        string access,
        IReadOnlyList<SessionOp> sessionOps
    )
    {
        var code = new CodeWriter();
        code.Line($"/// <summary>The session operations of service <c>{service.Id}</c>.</summary>");
        code.Open($"{access} sealed class {catalogName} : {S}.IOperationCatalog");
        code.Line("/// <summary>Catalog <c>info.version</c> written in <c>HELLO</c>.</summary>");
        code.Line($"public const string Version = {Quote(version)};");
        foreach (var op in sessionOps)
        {
            code.Line($"/// <summary>The composed path of <c>{op.Operation.Name}</c>.</summary>");
            code.Line($"public const string {op.Constant} = {Quote(op.ComposedPath)};");
        }

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            var composed = CatalogPath.Join(service.Pattern, hub.Pattern);
            code.Line($"/// <summary>The hub path of <c>{hub.Id}</c>.</summary>");
            code.Line($"public const string {HubPathConst(hub.Id)} = {Quote(composed)};");
            if (HubHasPush(hub))
            {
                code.Line(
                    $"/// <summary>The client channel of <c>{hub.Id}</c> (OT-SES-610).</summary>"
                );
                code.Line(
                    $"public const string {HubClientConst(hub.Id)} = {Quote(CatalogPath.Join(composed, "client"))};"
                );
            }
        }

        code.Line($"string {S}.IOperationCatalog.Version => Version;");
        code.Line("/// <summary>Looks up one operation by its composed path.</summary>");
        code.Open($"public bool TryGet(string key, out {S}.OperationDescriptor? operation)");
        code.Line("return Operations.TryGetValue(key, out operation);");
        code.Close();
        code.Open(
            $"private static readonly {Coll}.Dictionary<string, {S}.OperationDescriptor> Operations = new({Sys}.StringComparer.Ordinal)"
        );
        var descriptors = new List<string>();
        foreach (var op in sessionOps)
        {
            descriptors.Add(Descriptor(op));
        }

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (!HubHasPush(hub))
            {
                continue;
            }

            var hubConst = HubPathConst(hub.Id);
            var clientConst = HubClientConst(hub.Id);
            var roles = RolesLiteral(EffectiveRoles(hub.Security, service.Security));
            descriptors.Add(
                $"[{clientConst}] = new({clientConst}, {S}.CallShape.ClientChannel, [], {roles}, {hubConst})"
            );
        }

        for (var i = 0; i < descriptors.Count; i++)
        {
            code.Line(descriptors[i] + (i == descriptors.Count - 1 ? string.Empty : ","));
        }

        code.Close();
        code.Line(";");
        code.Close();
        return code.ToString();
    }

    private static string Descriptor(SessionOp op)
    {
        var shape = op.Operation.Shape switch
        {
            "unary" => "Unary",
            "server-stream" => "ServerStream",
            "client-stream" => "ClientStream",
            "duplex" => "Duplex",
            "push" => "Push",
            _ => "Unary",
        };
        var slots = string.Join(
            ", ",
            op.Operation.Parameters.Select(
                (p, i) =>
                {
                    var info = RequireSlot(p.Type, op.IsRecordOpen);
                    return $"new {S}.ParameterSlot({Quote(p.Name)}, {S}.SlotKind.{info.Kind})";
                }
            )
        );
        var roles = RolesLiteral(
            EffectiveRoles(op.Operation.Security, op.Hub?.Security, op.Service.Security)
        );
        var hub = op.Hub is null ? string.Empty : ", " + HubPathConst(op.Hub.Id);
        var record = op.IsRecordOpen ? ", recordHub: true" : string.Empty;
        var problems =
            op.Operation.Problems.Count == 0
                ? "[]"
                : "["
                    + string.Join(
                        ", ",
                        op.Operation.Problems.Select(p => p.ToString(CultureInfo.InvariantCulture))
                    )
                    + "]";
        return $"[{op.Constant}] = new({op.Constant}, {S}.CallShape.{shape}, [{slots}], {roles}{hub}{record}, problems: {problems})";
    }

    private static IReadOnlyList<string>? EffectiveRoles(
        CatalogSecurityInput? child,
        CatalogSecurityInput? parent,
        CatalogSecurityInput? root = null
    )
    {
        if (child is not null)
        {
            return child.Roles;
        }

        if (parent is not null)
        {
            return parent.Roles;
        }

        return root?.Roles ?? [];
    }

    private static string RolesLiteral(IReadOnlyList<string>? roles) =>
        roles is null ? "null"
        : roles.Count == 0 ? "[]"
        : "[" + string.Join(", ", roles.Select(Quote)) + "]";

    private static string Quote(string value)
    {
        var text = new StringBuilder(value.Length + 2);
        text.Append('"');
        foreach (var c in value)
        {
            if (c is '\\' or '"')
            {
                text.Append('\\');
            }

            text.Append(c);
        }

        text.Append('"');
        return text.ToString();
    }

    private static string Ident(string name) => s_keywords.Contains(name) ? "@" + name : name;

    private static string Camel(string name)
    {
        if (name.Length == 0)
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static List<(ITypeSymbol RequestType, string ParamName)> ValidatorEntries(
        IEnumerable<SessionOp> ops,
        string suffix
    )
    {
        var requests = new List<ITypeSymbol>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var op in ops.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            if (op.Operation.Request is not null && seen.Add(op.Operation.Request))
            {
                requests.Add(op.Operation.Request);
            }
        }

        if (requests.Count == 0)
        {
            return [];
        }

        var groups = requests.GroupBy(t => Camel(t.Name) + suffix, StringComparer.Ordinal).ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        foreach (var group in groups)
        {
            if (group.Count() == 1)
            {
                var ident = Ident(group.Key);
                names[group.First()] = ident;
                used.Add(ident);
            }
        }

        foreach (var group in groups)
        {
            if (group.Count() <= 1)
            {
                continue;
            }

            var index = 1;
            foreach (var type in group.OrderBy(TypeName, StringComparer.Ordinal))
            {
                string candidate;
                do
                {
                    candidate = Ident(group.Key + index.ToString(CultureInfo.InvariantCulture));
                    index++;
                } while (!used.Add(candidate));

                names[type] = candidate;
            }
        }

        return requests.Select(t => (t, names[t])).ToList();
    }

    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "abstract",
        "as",
        "base",
        "bool",
        "break",
        "byte",
        "case",
        "catch",
        "char",
        "checked",
        "class",
        "const",
        "continue",
        "decimal",
        "default",
        "delegate",
        "do",
        "double",
        "else",
        "enum",
        "event",
        "explicit",
        "extern",
        "false",
        "finally",
        "fixed",
        "float",
        "for",
        "foreach",
        "goto",
        "if",
        "implicit",
        "in",
        "int",
        "interface",
        "internal",
        "is",
        "lock",
        "long",
        "namespace",
        "new",
        "null",
        "object",
        "operator",
        "out",
        "override",
        "params",
        "private",
        "protected",
        "public",
        "readonly",
        "ref",
        "return",
        "sbyte",
        "sealed",
        "short",
        "sizeof",
        "stackalloc",
        "static",
        "string",
        "struct",
        "switch",
        "this",
        "throw",
        "true",
        "try",
        "typeof",
        "uint",
        "ulong",
        "unchecked",
        "unsafe",
        "ushort",
        "using",
        "virtual",
        "void",
        "volatile",
        "while",
    };

    private static string TypeName(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static INamedTypeSymbol HandlerTypeOf(SessionOp op) =>
        op.Hub?.Symbol as INamedTypeSymbol ?? ((IMethodSymbol)op.Operation.Symbol!).ContainingType;

    internal static bool IsPartialType(INamedTypeSymbol type, Compilation compilation)
    {
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
        {
            return false;
        }

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (
                reference.GetSyntax() is TypeDeclarationSyntax syntax
                && syntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool ImplementsSessionBoundHub(
        INamedTypeSymbol hubType,
        INamedTypeSymbol? sessionBoundHub
    )
    {
        if (sessionBoundHub is null)
        {
            return false;
        }

        foreach (var iface in hubType.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface, sessionBoundHub))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<INamedTypeSymbol, string> AllocateHubNames(
        CatalogServiceInput service,
        IReadOnlyList<SessionOp> dispatchable,
        DiSymbols di
    )
    {
        var hubs = new List<INamedTypeSymbol>();
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (hub.Symbol is INamedTypeSymbol hubType && seen.Add(hubType))
            {
                hubs.Add(hubType);
            }
        }

        var result = new Dictionary<INamedTypeSymbol, string>(SymbolEqualityComparer.Default);
        if (hubs.Count == 0)
        {
            return result;
        }

        var used = new HashSet<string>(StringComparer.Ordinal)
        {
            "serviceScopeFactory",
            "owner",
            "scope",
            "provider",
            "services",
            "bound",
            "server",
        };
        var singleOps = dispatchable
            .Where(o => o.Hub is null)
            .OrderBy(o => o.Constant, StringComparer.Ordinal)
            .ToList();
        var useDiScopeFactory = singleOps.Count > 0 && di.HasDiScopeFactory;
        if (singleOps.Count > 0 && !useDiScopeFactory)
        {
            foreach (var op in singleOps)
            {
                used.Add(Camel(op.Constant) + "Factory");
            }

            foreach (var (_, param) in ValidatorEntries(singleOps, "ValidatorFactory"))
            {
                used.Add(param.TrimStart('@'));
            }
        }

        foreach (
            var (_, param) in ValidatorEntries(
                dispatchable.Where(o => o.Hub is not null),
                "Validator"
            )
        )
        {
            used.Add(param.TrimStart('@'));
        }

        var groups = hubs.GroupBy(t => Camel(t.Name), StringComparer.Ordinal).ToList();
        foreach (var group in groups)
        {
            if (group.Count() == 1 && !used.Contains(group.Key))
            {
                used.Add(group.Key);
                result[group.First()] = Ident(group.Key);
            }
        }

        foreach (var group in groups)
        {
            if (group.Count() == 1 && result.ContainsKey(group.First()))
            {
                continue;
            }

            var index = 1;
            foreach (var type in group.OrderBy(TypeName, StringComparer.Ordinal))
            {
                string raw;
                do
                {
                    raw = group.Key + index.ToString(CultureInfo.InvariantCulture);
                    index++;
                } while (!used.Add(raw));

                result[type] = Ident(raw);
            }
        }

        return result;
    }

    private static INamedTypeSymbol? RecordHandlerInterface(
        INamedTypeSymbol hubType,
        INamedTypeSymbol? definition
    )
    {
        if (definition is null)
        {
            return null;
        }

        foreach (var iface in hubType.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, definition))
            {
                return iface;
            }
        }

        return null;
    }

    private sealed class SessionOp(
        CatalogServiceInput service,
        CatalogHubInput? hub,
        CatalogOperationInput operation,
        bool isRecordOpen,
        string constant,
        string composedPath
    )
    {
        internal CatalogServiceInput Service { get; } = service;

        internal CatalogHubInput? Hub { get; } = hub;

        internal CatalogOperationInput Operation { get; } = operation;

        internal bool IsRecordOpen { get; } = isRecordOpen;

        internal string Constant { get; } = constant;

        internal string ComposedPath { get; } = composedPath;
    }

    private sealed class RecordAdapter(
        CatalogHubInput hub,
        INamedTypeSymbol hubType,
        INamedTypeSymbol handlerInterface,
        string adapterName,
        string openConstant
    )
    {
        internal CatalogHubInput Hub { get; } = hub;

        internal INamedTypeSymbol HubType { get; } = hubType;

        internal INamedTypeSymbol HandlerInterface { get; } = handlerInterface;

        internal string AdapterName { get; } = adapterName;

        internal string OpenConstant { get; } = openConstant;
    }

    private sealed class DiSymbols(Compilation compilation)
    {
        internal INamedTypeSymbol? ServiceCollection { get; } =
            compilation.GetTypeByMetadataName(
                "Microsoft.Extensions.DependencyInjection.IServiceCollection"
            );

        internal INamedTypeSymbol? ServiceProvider { get; } =
            compilation.GetTypeByMetadataName("System.IServiceProvider");

        internal INamedTypeSymbol? ServiceScopeFactory { get; } =
            compilation.GetTypeByMetadataName(
                "Microsoft.Extensions.DependencyInjection.IServiceScopeFactory"
            );

        internal INamedTypeSymbol? ServiceProviderServiceExtensions { get; } =
            compilation.GetTypeByMetadataName(
                "Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions"
            );

        internal bool HasDiScopeFactory =>
            ServiceScopeFactory is not null && ServiceProviderServiceExtensions is not null;

        internal INamedTypeSymbol? EndpointRouteBuilder { get; } =
            compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder");

        internal INamedTypeSymbol? RestHostOptions { get; } =
            compilation.GetTypeByMetadataName("OpenTransport.Session.Rest.RestHostOptions");

        internal INamedTypeSymbol? WebSocketHost { get; } =
            compilation.GetTypeByMetadataName(
                "OpenTransport.Session.WebSocket.WebSocketSessionHost"
            );

        internal INamedTypeSymbol? WebTransportHost { get; } =
            compilation.GetTypeByMetadataName(
                "OpenTransport.Session.WebTransport.WebTransportSessionHost"
            );

        internal INamedTypeSymbol? HostLifetime { get; } =
            compilation.GetTypeByMetadataName(
                "Microsoft.Extensions.Hosting.IHostApplicationLifetime"
            );

        internal INamedTypeSymbol? ListenerOptions { get; } =
            compilation.GetTypeByMetadataName(
                "OpenTransport.WebTransport.WebTransportListenerOptions"
            );
    }
}
