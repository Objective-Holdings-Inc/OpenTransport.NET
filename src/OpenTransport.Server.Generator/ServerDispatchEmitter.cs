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
    private const string PushHubType = "OpenTransport.Session.IOpenTransportPushHub";

    internal static void Generate(
        SourceProductionContext output,
        Compilation compilation,
        IReadOnlyList<CatalogServiceInput> services,
        IReadOnlyList<CatalogServiceInput> contributors,
        CatalogInfo? catalog,
        ICollection<string> sharedNames
    )
    {
        var version = string.IsNullOrEmpty(catalog?.Version) ? "1.0" : catalog!.Version!;
        var callContext = compilation.GetTypeByMetadataName(CallContextType);
        var cancellationToken = compilation.GetTypeByMetadataName(CancellationTokenType);
        var recordHandler = compilation.GetTypeByMetadataName(RecordHandlerType);
        var di = new DiSymbols(compilation);
        var pushHints = PushHintNames(compilation, services, contributors);
        var pushHelpers = PushHelperNames(contributors);
        foreach (var service in services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            output.CancellationToken.ThrowIfCancellationRequested();
            service.SharedNames = sharedNames;
            foreach (
                var (hint, text) in ServiceFiles(
                    compilation,
                    service,
                    version,
                    callContext,
                    cancellationToken,
                    recordHandler,
                    di,
                    pushHints
                )
            )
            {
                output.AddSource(hint, text);
            }
        }

        foreach (var (hub, hubType) in PushHubs(contributors))
        {
            output.CancellationToken.ThrowIfCancellationRequested();
            var service = contributors.First(s => s.Hubs.Contains(hub));
            service.SharedNames = sharedNames;
            var helperName = pushHelpers[hubType];
            var ns = NamespaceOf(hubType);
            output.AddSource(
                pushHints[hubType] + ".PushHelpers.g.cs",
                Wrap(ns, ContributorPushText(service, hub, helperName))
            );
            if (!ImplementsPushHub(hubType))
            {
                var helper = "global::" + (ns is null ? string.Empty : ns + ".") + helperName;
                output.AddSource(
                    pushHints[hubType] + ".Push.g.cs",
                    Wrap(ns, PushPartialText(helper, hub, hubType))
                );
            }
        }
    }

    /// <summary>The hubs that declare a push, in a stable order.</summary>
    internal static IEnumerable<(CatalogHubInput Hub, INamedTypeSymbol Type)> PushHubs(
        IReadOnlyList<CatalogServiceInput> services
    )
    {
        foreach (var service in services.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
            {
                if (hub.Symbol is INamedTypeSymbol type && HubHasPush(hub))
                {
                    yield return (hub, type);
                }
            }
        }
    }

    internal static IEnumerable<ITypeSymbol> PushPayloads(
        IReadOnlyList<CatalogServiceInput> services
    ) =>
        PushHubs(services)
            .SelectMany(p => p.Hub.Operations.Where(o => o.Shape == "push"))
            .Select(o => o.Response)
            .OfType<ITypeSymbol>();

    internal static bool ImplementsPushHub(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(i => i.ToDisplayString() == PushHubType);

    /// <summary>The metadata names of the classes <see cref="Generate"/> writes for one composed service.</summary>
    internal static IEnumerable<string> PlannedTypes(
        Compilation compilation,
        CatalogServiceInput service
    )
    {
        if (
            service.Symbol is not INamedTypeSymbol serviceType
            || (service.Operations.Count == 0 && service.Hubs.Count == 0)
        )
        {
            yield break;
        }

        var prefix = MetadataPrefix(serviceType);
        var serviceName = CatalogPath.Pascal(service.Id);
        var di = new DiSymbols(compilation);
        if (di.RestHost is not null && di.EndpointRouteBuilder is not null)
        {
            yield return prefix + serviceName + "Rest";
        }

        if (!SessionOperations(service).Any())
        {
            yield break;
        }

        yield return prefix + serviceName + "Catalog";
        yield return prefix + serviceName + "Dispatcher";
        yield return prefix + serviceName + "Bindings";
        foreach (var hub in service.Hubs.Where(h => h.Record is not null))
        {
            yield return prefix + CatalogPath.Pascal(hub.Id) + "RecordHub";
        }
    }

    /// <summary>The namespace of a type with a trailing dot, as metadata names it; empty for the global namespace.</summary>
    internal static string MetadataPrefix(INamedTypeSymbol type)
    {
        var prefix = string.Empty;
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; )
        {
            // MetadataName has no keyword escape, unlike the display string.
            prefix = ns.MetadataName + "." + prefix;
            ns = ns.ContainingNamespace;
        }

        return prefix;
    }

    // {Name} when it is unique across the run without regard to case (hint names are compared so), else the metadata name.
    private static Dictionary<INamedTypeSymbol, string> PushHintNames(
        Compilation compilation,
        IReadOnlyList<CatalogServiceInput> services,
        IReadOnlyList<CatalogServiceInput> contributors
    )
    {
        var types = PushHubs(services)
            .Where(p => IsPartialType(p.Type, compilation) && !ImplementsPushHub(p.Type))
            .Concat(PushHubs(contributors))
            .Select(p => p.Type)
            .OrderBy(ServerCatalogGenerator.MetadataName, StringComparer.Ordinal)
            .ToList();
        var names = new Dictionary<INamedTypeSymbol, string>(SymbolEqualityComparer.Default);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in types)
        {
            var shared = types.Count(t =>
                string.Equals(t.Name, type.Name, StringComparison.OrdinalIgnoreCase)
            );
            var name =
                shared == 1
                    ? type.Name
                    : ServerCatalogGenerator.MetadataName(type).Replace('+', '.');
            var candidate = name;
            for (var i = 1; !used.Add(candidate); i++)
            {
                candidate = name + "_" + i.ToString(CultureInfo.InvariantCulture);
            }

            names[type] = candidate;
        }

        return names;
    }

    private static IEnumerable<(string Hint, string Text)> ServiceFiles(
        Compilation compilation,
        CatalogServiceInput service,
        string version,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        INamedTypeSymbol? recordHandler,
        DiSymbols di,
        Dictionary<INamedTypeSymbol, string> pushHints
    )
    {
        var serviceType = service.Symbol as INamedTypeSymbol;
        if (serviceType is null || (service.Operations.Count == 0 && service.Hubs.Count == 0))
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
        var emitRest = di.RestHost is not null && di.EndpointRouteBuilder is not null;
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
                            includeAdd: di.ServiceCollection is not null,
                            registersCors: di.CorsRegistration is not null
                        )
                    )
                );
            }

            yield break;
        }

        var dispatchable = sessionOps
            .Where(o => o.Operation.Shape != "push" && !o.IsRecordOpen)
            .ToList();
        var hubNames = HubNames.Allocate(service, dispatchable);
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
                Wrap(
                    ns,
                    RecordHubText(
                        catalogName,
                        adapterName,
                        access,
                        hub,
                        iface,
                        open.Constant,
                        service.SharedNames
                    )
                )
            );
        }

        var boundPushHubs = new List<INamedTypeSymbol>();
        var qualifiedBindings = "global::" + (ns is null ? string.Empty : ns + ".") + bindingsName;
        foreach (var (hub, hubType) in PushHubs([service]))
        {
            var implemented = ImplementsPushHub(hubType);
            if (!implemented && !IsPartialType(hubType, compilation))
            {
                continue;
            }

            boundPushHubs.Add(hubType);
            if (!implemented)
            {
                yield return (
                    pushHints[hubType] + ".Push.g.cs",
                    Wrap(NamespaceOf(hubType), PushPartialText(qualifiedBindings, hub, hubType))
                );
            }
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
                        includeAdd: false,
                        registersCors: di.CorsRegistration is not null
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
        && op.Shape
            is "unary"
                or "server-stream"
                or "client-stream"
                or "file-download"
                or "file-upload";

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
        var shape = CallShapeName(op.Operation.Shape);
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
        var file = FileContractLiteral(op.Operation);
        return $"[{op.Constant}] = new({op.Constant}, {S}.CallShape.{shape}, [{slots}], {roles}{hub}{record}, problems: {problems}{file})";
    }

    private static string CallShapeName(string shape) =>
        shape switch
        {
            "unary" => "Unary",
            "server-stream" => "ServerStream",
            "client-stream" => "ClientStream",
            "duplex" => "Duplex",
            "push" => "Push",
            "file-download" => "FileDownload",
            "file-upload" => "FileUpload",
            _ => "Unary",
        };

    private static string FileContractLiteral(CatalogOperationInput op)
    {
        var expression = FileContractExpression(op);
        return expression is null ? string.Empty : ", file: " + expression;
    }

    private static string? FileContractExpression(CatalogOperationInput op)
    {
        if (op.File is not { } f)
        {
            return null;
        }

        var media = string.Join(", ", f.MediaTypes.Select(Quote));
        if (op.Shape == "file-download")
        {
            var disp = f.Disposition == "inline" ? "Inline" : "Attachment";
            return $"{S}.FileContract.ForDownload([{media}], {f.MaxFileBytes.ToString(CultureInfo.InvariantCulture)}L, {S}.FileDisposition.{disp})";
        }

        return $"{S}.FileContract.ForUpload([{media}], {f.MaxFileBytes.ToString(CultureInfo.InvariantCulture)}L, {f.MaxTotalBytes.ToString(CultureInfo.InvariantCulture)}L, {f.MinFiles.ToString(CultureInfo.InvariantCulture)}, {f.MaxFiles.ToString(CultureInfo.InvariantCulture)})";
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
        "await",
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

    // Calls through the type that first declared the method (stopping before a covariant return-type change),
    // so an unattributed overload or internal `new` member on a derived hub cannot hijack dispatch while
    // virtual dispatch still reaches overrides.
    internal static INamedTypeSymbol InvocationTargetType(IMethodSymbol method)
    {
        var target = method;
        for (
            var overridden = method.OverriddenMethod;
            overridden is not null;
            overridden = overridden.OverriddenMethod
        )
        {
            if (!SymbolEqualityComparer.Default.Equals(overridden.ReturnType, method.ReturnType))
            {
                break;
            }

            target = overridden;
        }

        return target.ContainingType;
    }

    private static string InvokeReceiver(
        string receiver,
        IMethodSymbol method,
        INamedTypeSymbol? hubType
    )
    {
        if (hubType is null)
        {
            return receiver;
        }

        var targetType = InvocationTargetType(method);
        return SymbolEqualityComparer.Default.Equals(targetType, hubType)
            ? receiver
            : $"(({TypeName(targetType)}){receiver})";
    }

    internal static bool IsPartialType(INamedTypeSymbol type, Compilation compilation)
    {
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
        {
            return false;
        }

        // A nested hub can be completed only when every type around it can.
        for (
            INamedTypeSymbol? current = type;
            current is not null;
            current = current.ContainingType
        )
        {
            if (
                current.IsGenericType
                || !current.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is TypeDeclarationSyntax syntax
                    && syntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))
                )
            )
            {
                return false;
            }
        }

        return true;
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

    // One allocation per service of the variable names of its hubs, shared by every generated member.
    private sealed class HubNames
    {
        private readonly Dictionary<INamedTypeSymbol, string> _hubs = new(
            SymbolEqualityComparer.Default
        );
        private readonly Dictionary<INamedTypeSymbol, string> _records = new(
            SymbolEqualityComparer.Default
        );

        internal static HubNames Allocate(
            CatalogServiceInput service,
            IReadOnlyList<SessionOp> dispatchable
        )
        {
            var used = new HashSet<string>(StringComparer.Ordinal)
            {
                "owner",
                "server",
                "bound",
                "services",
                "scope",
                "provider",
                "serviceScopeFactory",
                "hubServices",
                "hubOperationHooks",
                "operation",
                "cancellationToken",
            };
            var singleOps = dispatchable.Where(o => o.Hub is null).ToList();
            foreach (
                var (_, name) in ValidatorEntries(
                        dispatchable.Where(o => o.Hub is not null),
                        "Validator"
                    )
                    .Concat(ValidatorEntries(singleOps, "ValidatorFactory"))
            )
            {
                used.Add(name.TrimStart('@'));
            }

            foreach (var op in singleOps)
            {
                used.Add(Camel(op.Constant) + "Factory");
            }

            var hubs = service
                .Hubs.OrderBy(h => h.Id, StringComparer.Ordinal)
                .Where(h => h.Symbol is INamedTypeSymbol)
                .Select(h => (Hub: h, Type: (INamedTypeSymbol)h.Symbol!))
                .ToList();
            var result = new HubNames();
            var clashing = new List<(CatalogHubInput Hub, INamedTypeSymbol Type)>();
            foreach (var entry in hubs)
            {
                var name = Camel(entry.Type.Name);
                if (hubs.Count(h => Camel(h.Type.Name) == name) == 1 && used.Add(name))
                {
                    result._hubs[entry.Type] = name;
                }
                else
                {
                    clashing.Add(entry);
                }
            }

            foreach (var (hub, type) in clashing)
            {
                result._hubs[type] = Unique(used, Camel(CatalogPath.Pascal(hub.Id)) + "Hub");
            }

            foreach (var (_, type) in hubs)
            {
                result._records[type] = Unique(used, result._hubs[type] + "Record");
            }

            return result;
        }

        internal string Of(INamedTypeSymbol hubType) => _hubs[hubType];

        internal string Record(INamedTypeSymbol hubType) => _records[hubType];

        private static string Unique(HashSet<string> used, string name)
        {
            var candidate = name;
            for (var i = 1; !used.Add(candidate); i++)
            {
                candidate = name + i.ToString(CultureInfo.InvariantCulture);
            }

            return candidate;
        }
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

        internal INamedTypeSymbol? ServiceCollectionDescriptorExtensions { get; } =
            compilation.GetTypeByMetadataName(
                "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"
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

        internal INamedTypeSymbol? RestHost { get; } =
            compilation.GetTypeByMetadataName("OpenTransport.Session.Rest.RestHost");

        internal INamedTypeSymbol? WebSocketHost { get; } =
            compilation.GetTypeByMetadataName(
                "OpenTransport.Session.WebSocket.WebSocketSessionHost"
            );

        internal INamedTypeSymbol? CorsRegistration { get; } =
            compilation.GetTypeByMetadataName(
                "OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions"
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
