using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

internal static partial class ServerDispatchEmitter
{
    private static string BindingsText(
        CatalogServiceInput service,
        string catalogName,
        string dispatcherName,
        string bindingsName,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        IReadOnlyList<SessionOp> restOps,
        IReadOnlyList<RecordAdapter> records,
        IReadOnlyList<INamedTypeSymbol> boundPushHubs,
        HubNames hubNames,
        DiSymbols di
    )
    {
        var code = new CodeWriter();
        var bindParams = new List<string>();
        var bindArgs = new List<string>();
        var bindNullChecks = new List<string>();
        var singleOps = dispatchable
            .Where(o => o.Hub is null)
            .OrderBy(o => o.Constant, StringComparer.Ordinal)
            .ToList();
        var hasSingleOps = singleOps.Count > 0;
        var useDiScopeFactory = hasSingleOps && di.HasDiScopeFactory;
        if (useDiScopeFactory)
        {
            bindParams.Add(
                "global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory serviceScopeFactory"
            );
            bindArgs.Add("serviceScopeFactory");
            bindNullChecks.Add("serviceScopeFactory");
        }
        else if (hasSingleOps)
        {
            foreach (var op in singleOps)
            {
                var endpointType = TypeName(HandlerTypeOf(op));
                var param = Ident(Camel(op.Constant) + "Factory");
                bindParams.Add($"{Sys}.Func<{endpointType}> {param}");
                bindArgs.Add(param);
                bindNullChecks.Add(param);
            }
        }

        var hubParams = new Dictionary<INamedTypeSymbol, string>(SymbolEqualityComparer.Default);
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (hub.Symbol is not INamedTypeSymbol hubType)
            {
                continue;
            }

            var hasDispatch = dispatchable.Any(o => o.Hub == hub);
            var hasPush = boundPushHubs.Contains(hubType, SymbolEqualityComparer.Default);
            if (!hasDispatch && !hasPush)
            {
                continue;
            }

            var param = Ident(hubNames.Of(hubType));
            hubParams.Add(hubType, param);
            bindParams.Add($"{TypeName(hubType)} {param}");
            bindNullChecks.Add(param);
            if (hasDispatch)
            {
                bindArgs.Add(param);
            }
        }

        var recordExprs = new List<string>();
        foreach (var record in records.OrderBy(r => r.Hub.Id, StringComparer.Ordinal))
        {
            if (!hubParams.TryGetValue(record.HubType, out var hubParam))
            {
                hubParam = Ident(hubNames.Record(record.HubType));
                bindParams.Add($"{TypeName(record.HubType)} {hubParam}");
                bindNullChecks.Add(hubParam);
            }

            recordExprs.Add($"new {record.AdapterName}({hubParam})");
        }

        var validatorParams = new List<string>();
        var validatorArgs = new List<string>();
        foreach (
            var (requestType, param) in ValidatorEntries(
                dispatchable.Where(o => o.Hub is not null),
                "Validator"
            )
        )
        {
            validatorParams.Add($"{S}.IRequestValidator<{TypeName(requestType)}>? {param} = null");
            validatorArgs.Add(param);
        }

        if (hasSingleOps && !useDiScopeFactory)
        {
            foreach (var (requestType, param) in ValidatorEntries(singleOps, "ValidatorFactory"))
            {
                validatorParams.Add(
                    $"{Sys}.Func<{S}.IRequestValidator<{TypeName(requestType)}>>? {param} = null"
                );
                validatorArgs.Add(param);
            }
        }

        var hasHubOps = dispatchable.Any(o => o.Hub is not null);
        var hookParams = hasHubOps
            ? new[]
            {
                $"{Sys}.IServiceProvider? hubServices = null",
                $"{Coll}.IReadOnlyList<{S}.IOpenTransportHubOperationHook>? hubOperationHooks = null",
            }
            : [];
        var hookArgs = hasHubOps ? new[] { "hubServices", "hubOperationHooks" } : [];

        code.Line(
            "/// <summary>Typed registration of this service: catalog, dispatcher and record hubs, no reflection.</summary>"
        );
        code.Open($"{access} static class {bindingsName}");
        code.Line(
            "/// <summary>Builds the catalog, the dispatcher and the record hubs a <c>SessionServer</c> takes.</summary>"
        );
        var bindAllParams = bindParams.Concat(validatorParams).Concat(hookParams).ToList();
        var bindSignature =
            bindAllParams.Count == 0
                ? $"{access} static ({S}.IOperationCatalog Catalog, {S}.IOperationHandler Handler, {Coll}.IReadOnlyList<{S}.IRecordHub> Records) Bind()"
                : $"{access} static ({S}.IOperationCatalog Catalog, {S}.IOperationHandler Handler, {Coll}.IReadOnlyList<{S}.IRecordHub> Records) Bind({string.Join(", ", bindAllParams)})";
        code.Open(bindSignature);
        foreach (var name in bindNullChecks)
        {
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({name});");
        }

        var dispatcherArgs = bindArgs.Concat(validatorArgs).Concat(hookArgs).ToList();
        var handler =
            dispatcherArgs.Count == 0
                ? $"new {dispatcherName}()"
                : $"new {dispatcherName}({string.Join(", ", dispatcherArgs)})";
        var recordList = recordExprs.Count == 0 ? "[]" : "[" + string.Join(", ", recordExprs) + "]";
        code.Line($"return (new {catalogName}(), {handler}, {recordList});");
        code.Close();

        code.Line(
            "/// <summary>Builds one <see cref=\""
                + S
                + ".SessionHandlerScope\"/> from authored instances (OT-SES-600).</summary>"
        );
        var baseScopeParams = bindParams.Concat(validatorParams).ToList();
        var scopeParamList = baseScopeParams
            .Concat([$"{Sys}.IAsyncDisposable? owner = null"])
            .Concat(hookParams)
            .ToList();
        code.Open(
            $"{access} static {S}.SessionHandlerScope CreateScope({string.Join(", ", scopeParamList)})"
        );
        foreach (var name in bindNullChecks)
        {
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({name});");
        }

        var bindCallArgs = bindNullChecks.Concat(validatorArgs).Concat(hookArgs).ToList();
        var bindCall =
            bindCallArgs.Count == 0 ? "Bind()" : $"Bind({string.Join(", ", bindCallArgs)})";
        code.Line("var bound = " + bindCall + ";");
        var attachTargets = boundPushHubs.Select(t => hubParams[t]).ToList();
        if (attachTargets.Count == 0)
        {
            code.Line($"return new {S}.SessionHandlerScope(bound.Handler, bound.Records, owner);");
        }
        else
        {
            code.Line(
                $"return new {S}.SessionHandlerScope(bound.Handler, bound.Records, owner, server =>"
            );
            code.Line("{");
            code.Indented(() =>
            {
                foreach (var target in attachTargets)
                {
                    code.Line(
                        $"(({S}.IOpenTransportPushHub){target}).BindOpenTransportSession(server);"
                    );
                }
            });
            code.Line("});");
        }

        code.Close();

        var boundSessionPushHubs = service
            .Hubs.Where(h =>
                HubHasPush(h)
                && h.Symbol is INamedTypeSymbol { IsStatic: false } hubType
                && boundPushHubs.Contains(hubType, SymbolEqualityComparer.Default)
            )
            .OrderBy(h => h.Id, StringComparer.Ordinal)
            .ToList();

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (HubHasPush(hub))
            {
                code.Line(
                    $"/// <summary>Waits until the client channel of <c>{hub.Id}</c> takes calls (OT-SES-610); false when the session or the hub ends first.</summary>"
                );
                code.Open(
                    $"{access} static {Tasks}.ValueTask<bool> {ClientReadyMethodName(hub.Id)}({S}.SessionServer server, {Threading}.CancellationToken cancellationToken)"
                );
                code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(server);");
                code.Line(
                    $"return server.WhenClientChannelReadyAsync({catalogName}.{HubPathConst(hub.Id)}, cancellationToken);"
                );
                code.Close();
            }

            WritePushHelpers(
                code,
                hub,
                access,
                op => catalogName + "." + ConstName(hub.Id, op.Name)
            );
        }

        WriteGroupExtensions(code, catalogName, access, boundSessionPushHubs);

        if (di.ServiceCollection is not null)
        {
            WriteAddHelper(
                code,
                service,
                catalogName,
                access,
                dispatchable,
                restOps,
                records,
                boundPushHubs,
                boundSessionPushHubs,
                di,
                mapsRest: di.RestHost is not null && di.EndpointRouteBuilder is not null,
                registersCors: di.CorsRegistration is not null
            );
        }

        var emitDiScope = di.ServiceProvider is not null && di.ServiceCollection is not null;
        if (emitDiScope)
        {
            WriteDiCreateScope(
                code,
                service,
                access,
                dispatchable,
                records,
                boundPushHubs,
                boundSessionPushHubs,
                hubNames,
                useDiScopeFactory,
                hasHubOps
            );
            WriteDiCreateScopeAsync(
                code,
                service,
                access,
                dispatchable,
                records,
                boundPushHubs,
                boundSessionPushHubs,
                useDiScopeFactory,
                hasHubOps
            );
            if (hasHubOps)
            {
                WriteResolveHubOperationHooks(code);
            }
        }

        if (di.EndpointRouteBuilder is not null && di.WebSocketHost is not null && emitDiScope)
        {
            WriteMapHelper(
                code,
                service,
                catalogName,
                access,
                di.HostLifetime is not null,
                registersCors: di.CorsRegistration is not null
            );
        }

        if (di.WebTransportHost is not null && di.ListenerOptions is not null && emitDiScope)
        {
            WriteStartHelper(
                code,
                service,
                catalogName,
                access,
                di.HostLifetime is not null,
                registersCors: di.CorsRegistration is not null
            );
        }

        var pushTypes = service
            .Hubs.SelectMany(h => h.Operations.Where(o => o.Shape == "push" && OnSession(o)))
            .Select(o => o.Response)
            .OfType<ITypeSymbol>()
            .ToList();
        WireHelpers(code, DistinctTypes(pushTypes), service.SharedNames);
        code.Close();
        return code.ToString();
    }

    private static void WriteGroupExtensions(
        CodeWriter code,
        string catalogName,
        string access,
        List<CatalogHubInput> pushHubs
    )
    {
        foreach (var hub in pushHubs)
        {
            var hubType = (INamedTypeSymbol)hub.Symbol!;
            var hubTypeName = TypeName(hubType);
            var descriptorName = HubGroupDescriptorName(hub.Id);
            var ops = hub
                .Operations.Where(o => o.Shape == "push" && OnSession(o))
                .OrderBy(o => o.Name, StringComparer.Ordinal)
                .ToList();
            foreach (var op in ops)
            {
                var payloadType = TypeName(
                    op.Response
                        ?? throw new InvalidOperationException(
                            "A push operation carries a payload type."
                        )
                );
                var methodName = Ident(CatalogPath.Pascal(op.Name)) + "Async";
                var keyExpr = catalogName + "." + ConstName(hub.Id, op.Name);
                code.Line(
                    $"/// <summary>Publishes the <c>{op.Name}</c> push to the target group (OT-SES-601, OT-SES-611).</summary>"
                );
                code.Open(
                    $"{access} static {Tasks}.ValueTask {methodName}(this {S}.IClientProxy<{hubTypeName}> clients, {payloadType} value, {Threading}.CancellationToken cancellationToken = default)"
                );
                code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(clients);");
                code.Line($"{payloadType} captured = value;");
                code.Line(
                    $"return clients.SendAsync({keyExpr}, (codec, output) => Write(codec, output, captured), cancellationToken);"
                );
                code.Close();
            }

            code.Open(
                $"private sealed class {descriptorName} : {S}.IOpenTransportHubGroupDescriptor<{hubTypeName}>"
            );
            code.Line($"internal static readonly {descriptorName} Instance = new();");
            code.Line($"public string HubKey => {catalogName}.{HubPathConst(hub.Id)};");
            code.Open(
                $"public bool TryDispatch(string operationKey, {Sys}.ReadOnlySpan<byte> messagePackValue, {S}.IOpenTransportPushDelivery delivery)"
            );
            foreach (var op in ops)
            {
                var payloadType = TypeName(
                    op.Response
                        ?? throw new InvalidOperationException(
                            "A push operation carries a payload type."
                        )
                );
                var keyExpr = catalogName + "." + ConstName(hub.Id, op.Name);
                code.Open(
                    $"if (string.Equals(operationKey, {keyExpr}, {Sys}.StringComparison.Ordinal))"
                );
                code.Line(
                    $"return delivery.Deliver<{payloadType}>(operationKey, messagePackValue, static ({S}.SessionCodecKind codec, {Sys}.ReadOnlySpan<byte> input, out {payloadType} item) => Read(codec, input, out item), static (codec, output, item) => Write(codec, output, item));"
                );
                code.Close();
            }

            code.Line("return false;");
            code.Close();
            code.Close();
        }
    }

    private static string HubGroupDescriptorName(string hubId) =>
        "GroupDescriptor_" + CatalogPath.Pascal(hubId);

    private static string WriteGroupManagerAttach(
        CodeWriter code,
        string provider,
        string createdVar,
        List<CatalogHubInput> pushHubs
    )
    {
        for (var i = 0; i < pushHubs.Count; i++)
        {
            var hubTypeName = TypeName((INamedTypeSymbol)pushHubs[i].Symbol!);
            code.Line(
                $"var otGroup{i} = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.IGroupManager<{hubTypeName}>>({provider});"
            );
        }

        code.Line($"var otBaseAttach = {createdVar}.Attach;");
        code.Line($"{Sys}.Action<{S}.SessionServer> otBindAttach = otServer =>");
        code.Line("{");
        code.Indented(() =>
        {
            code.Line("otBaseAttach?.Invoke(otServer);");
            for (var i = 0; i < pushHubs.Count; i++)
            {
                var hubTypeName = TypeName((INamedTypeSymbol)pushHubs[i].Symbol!);
                code.Open($"if (otGroup{i} is {S}.GroupManager<{hubTypeName}> otBoundGroup{i})");
                code.Line($"otBoundGroup{i}.BindSession(otServer);");
                code.Close();
            }
        });
        code.Line("};");
        return "otBindAttach";
    }

    private static void WriteAddHelper(
        CodeWriter code,
        CatalogServiceInput service,
        string catalogName,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        IReadOnlyList<SessionOp> restOps,
        IReadOnlyList<RecordAdapter> records,
        IReadOnlyList<INamedTypeSymbol> boundPushHubs,
        List<CatalogHubInput> pushHubs,
        DiSymbols di,
        bool mapsRest,
        bool registersCors
    )
    {
        var serviceName = CatalogPath.Pascal(service.Id);
        code.Line(
            "/// <summary>Registers the catalog, single endpoint classes, and hub types of this service.</summary>"
        );
        var addSignature = registersCors
            ? $"{access} static global::Microsoft.Extensions.DependencyInjection.IServiceCollection Add{serviceName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, string? corsPolicyName = null)"
            : $"{access} static global::Microsoft.Extensions.DependencyInjection.IServiceCollection Add{serviceName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)";
        code.Open(addSignature);
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
        code.Line(
            $"global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<{catalogName}>(services);"
        );
        var registered = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (
            var handlerType in dispatchable
                .Concat(restOps)
                .Select(HandlerTypeOf)
                .OrderBy(TypeName, StringComparer.Ordinal)
        )
        {
            if (registered.Add(handlerType))
            {
                code.Line(
                    $"global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<{TypeName(handlerType)}>(services);"
                );
            }
        }

        foreach (var record in records)
        {
            if (registered.Add(record.HubType))
            {
                code.Line(
                    $"global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<{TypeName(record.HubType)}>(services);"
                );
            }
        }

        foreach (var hubType in boundPushHubs)
        {
            if (registered.Add(hubType))
            {
                code.Line(
                    $"global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<{TypeName(hubType)}>(services);"
                );
            }
        }

        if (pushHubs.Count > 0 && di.ServiceCollectionDescriptorExtensions is not null)
        {
            const string desc =
                "global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";
            const string prov =
                "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
            code.Line(
                $"{desc}.TryAddSingleton<{S}.IOpenTransportBackplane>(services, static _ => new {S}.InMemoryBackplane());"
            );
            foreach (var hub in pushHubs)
            {
                var hubTypeName = TypeName((INamedTypeSymbol)hub.Symbol!);
                var descriptorName = HubGroupDescriptorName(hub.Id);
                code.Line(
                    $"{desc}.TryAddSingleton<{S}.IOpenTransportHubGroupDescriptor<{hubTypeName}>>(services, {descriptorName}.Instance);"
                );
                code.Line(
                    $"{desc}.TryAddSingleton<{S}.HubContext<{hubTypeName}>>(services, static sp => new {S}.HubContext<{hubTypeName}>({prov}.GetRequiredService<{S}.IOpenTransportBackplane>(sp), {prov}.GetRequiredService<{S}.IOpenTransportHubGroupDescriptor<{hubTypeName}>>(sp), sp));"
                );
                code.Line(
                    $"{desc}.TryAddSingleton<{S}.IHubContext<{hubTypeName}>>(services, static sp => {prov}.GetRequiredService<{S}.HubContext<{hubTypeName}>>(sp));"
                );
                code.Line(
                    $"{desc}.TryAddScoped<{S}.GroupManager<{hubTypeName}>>(services, static sp => new {S}.GroupManager<{hubTypeName}>({prov}.GetRequiredService<{S}.HubContext<{hubTypeName}>>(sp)));"
                );
                code.Line(
                    $"{desc}.TryAddScoped<{S}.IGroupManager<{hubTypeName}>>(services, static sp => {prov}.GetRequiredService<{S}.GroupManager<{hubTypeName}>>(sp));"
                );
            }
        }

        if (registersCors)
        {
            // The allowed-origin list (OT-SES-012) is registered for every transport of this service, WebSocket and
            // WebTransport included. When corsPolicyName is non-null, it binds this service to that named policy.
            code.Open("if (corsPolicyName is null)");
            code.Line(
                "global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.AddOpenTransportCors(services);"
            );
            code.Close();
            code.Open("else");
            code.Line(
                $"global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.BindOpenTransportCorsPolicy(services, {Quote(service.Id)}, corsPolicyName);"
            );
            code.Close();
        }

        if (mapsRest)
        {
            code.Line(RestRegistration);
        }

        code.Line("return services;");
        code.Close();
    }

    private static void WriteMapHelper(
        CodeWriter code,
        CatalogServiceInput service,
        string catalogName,
        string access,
        bool hasLifetime,
        bool registersCors
    )
    {
        var serviceName = CatalogPath.Pascal(service.Id);
        var mount = service.Mount ?? service.Id;
        code.Line(
            "/// <summary>Maps the WebSocket host and drains accepted sessions until the application stops.</summary>"
        );
        code.Open(
            $"{access} static global::OpenTransport.Session.WebSocket.WebSocketSessionHost Map{serviceName}WebSocket(this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, {S}.SessionOptions options, {S}.ICredentialValidator validator, int maxSessions, string? corsPolicyName = null)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(endpoints);");
        code.Line("var services = endpoints.ServiceProvider;");
        if (registersCors)
        {
            code.Line(
                $"var resolvedCorsPolicyName = corsPolicyName ?? global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.GetOpenTransportCorsPolicyName(services, {Quote(service.Id)});"
            );
        }
        else
        {
            code.Line("var resolvedCorsPolicyName = corsPolicyName;");
        }

        code.Line(
            $"var catalog = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{catalogName}>(services);"
        );
        code.Line(
            $"var host = global::OpenTransport.Session.WebSocket.WebSocketSessionEndpointRouteBuilderExtensions.MapOpenTransportWebSocket(endpoints, {Quote(mount)}, options, validator, catalog, maxSessions, (context, ct) => CreateScopeAsync(services, context, ct), resolvedCorsPolicyName);"
        );
        if (hasLifetime)
        {
            code.Line(
                "var lifetime = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Microsoft.Extensions.Hosting.IHostApplicationLifetime>(services);"
            );
            code.Open("if (lifetime is not null)");
            code.Line("lifetime.ApplicationStopping.Register(() => host.TakingSessions = false);");
            code.Close();
        }

        code.Line("_ = DrainWebSocketAsync(host);");
        code.Line("return host;");
        code.Close();
        code.Open(
            $"private static async {Tasks}.Task DrainWebSocketAsync(global::OpenTransport.Session.WebSocket.WebSocketSessionHost host)"
        );
        WriteDrainLoop(code, "host.AcceptAsync()", "AwaitWebSocketAsync");
        code.Close();
        code.Open(
            $"private static async {Tasks}.Task AwaitWebSocketAsync(global::OpenTransport.Session.WebSocket.WebSocketServerSession session)"
        );
        code.Open("try");
        code.Line("await session.Transport.WhenClosed.ConfigureAwait(false);");
        code.Close();
        code.Open("finally");
        code.Line("await session.DisposeAsync().ConfigureAwait(false);");
        code.Close();
        code.Close();
    }

    private static void WriteStartHelper(
        CodeWriter code,
        CatalogServiceInput service,
        string catalogName,
        string access,
        bool hasLifetime,
        bool registersCors
    )
    {
        var serviceName = CatalogPath.Pascal(service.Id);
        var mount = service.Mount ?? service.Id;
        code.Line(
            "/// <summary>Starts the WebTransport host and drains accepted sessions until the application stops.</summary>"
        );
        code.Open(
            $"{access} static {Tasks}.Task<global::OpenTransport.Session.WebTransport.WebTransportSessionHost> Start{serviceName}WebTransport(global::OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions, {S}.SessionOptions options, {S}.ICredentialValidator validator, int maxSessions, {Sys}.IServiceProvider services, {Threading}.CancellationToken cancellationToken = default, string? corsPolicyName = null)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(options);");
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
        code.Open("if (options.RateLimiter is null)");
        code.Line(
            $"var rateLimiter = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.IOpenTransportRateLimiter>(services);"
        );
        code.Open("if (rateLimiter is not null)");
        code.Line("options = options.WithRateLimiter(rateLimiter);");
        code.Close();
        code.Close();
        code.Open("if (options.OriginPolicy is null)");
        if (registersCors)
        {
            code.Line(
                $"var resolvedCorsPolicyName = corsPolicyName ?? global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.GetOpenTransportCorsPolicyName(services, {Quote(service.Id)});"
            );
            code.Line(
                "var originPolicy = global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.GetOpenTransportOriginPolicy(services, resolvedCorsPolicyName);"
            );
        }
        else
        {
            code.Line(
                $"var originPolicy = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.IOpenTransportOriginPolicy>(services);"
            );
        }

        code.Open("if (originPolicy is not null)");
        code.Line("options = options.WithOriginPolicy(originPolicy);");
        code.Close();
        code.Close();
        code.Open("if (options.ExceptionMapper is null)");
        code.Line(
            $"var exceptionMapper = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.IOpenTransportExceptionMapper>(services);"
        );
        code.Open("if (exceptionMapper is not null)");
        code.Line("options = options.WithExceptionMapper(exceptionMapper);");
        code.Close();
        code.Close();
        code.Line(
            $"var catalog = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{catalogName}>(services);"
        );
        code.Line(
            $"return Start{serviceName}WebTransportCoreAsync(listenerOptions, options, validator, catalog, maxSessions, services, cancellationToken);"
        );
        code.Close();
        code.Open(
            $"private static async {Tasks}.Task<global::OpenTransport.Session.WebTransport.WebTransportSessionHost> Start{serviceName}WebTransportCoreAsync(global::OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions, {S}.SessionOptions options, {S}.ICredentialValidator validator, {catalogName} catalog, int maxSessions, {Sys}.IServiceProvider services, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line(
            $"var subjectRevoker = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.SubjectRevoker>(services);"
        );
        code.Line(
            "var host = await global::OpenTransport.Session.WebTransport.WebTransportSessionHost.ListenAsync(listenerOptions, "
                + Quote(mount)
                + ", global::System.Array.Empty<string>(), options, validator, catalog, maxSessions, (context, ct) => CreateScopeAsync(services, context, ct), cancellationToken).ConfigureAwait(false);"
        );
        code.Open("try");
        code.Open("if (subjectRevoker is not null)");
        code.Line("host.AttachSubjectRevoker(subjectRevoker);");
        code.Close();
        if (hasLifetime)
        {
            code.Line(
                "var lifetime = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Microsoft.Extensions.Hosting.IHostApplicationLifetime>(services);"
            );
            code.Open("if (lifetime is not null)");
            code.Line("lifetime.ApplicationStopping.Register(() => host.TakingSessions = false);");
            code.Close();
        }

        code.Line("_ = DrainWebTransportAsync(host);");
        code.Line("return host;");
        code.Close();
        code.Open("catch");
        code.Line("await host.DisposeAsync().ConfigureAwait(false);");
        code.Line("await host.Listener.DisposeAsync().ConfigureAwait(false);");
        code.Line("throw;");
        code.Close();
        code.Close();
        code.Open(
            $"private static async {Tasks}.Task DrainWebTransportAsync(global::OpenTransport.Session.WebTransport.WebTransportSessionHost host)"
        );
        WriteDrainLoop(code, "host.AcceptAsync()", "AwaitWebTransportAsync");
        code.Close();
        code.Open(
            $"private static async {Tasks}.Task AwaitWebTransportAsync(global::OpenTransport.Session.WebTransport.WebTransportServerSession session)"
        );
        code.Open("try");
        code.Line("await session.Transport.WhenClosed.ConfigureAwait(false);");
        code.Close();
        code.Open("finally");
        code.Line("await session.DisposeAsync().ConfigureAwait(false);");
        code.Close();
        code.Close();
    }

    private static void WriteDrainLoop(CodeWriter code, string accept, string awaiter)
    {
        code.Open("try");
        code.Open($"await foreach (var session in {accept})");
        code.Line($"_ = {awaiter}(session);");
        code.Close();
        code.Close();
        code.Open($"catch ({Sys}.OperationCanceledException)");
        code.Line("// The host stopped taking sessions.");
        code.Close();
    }

    private static List<INamedTypeSymbol> SelectHubsToResolve(
        CatalogServiceInput service,
        IReadOnlyList<RecordAdapter> records,
        IReadOnlyList<INamedTypeSymbol> boundPushHubs
    )
    {
        var hubsToResolve = new List<INamedTypeSymbol>();
        var recordOnlyHubs = new List<INamedTypeSymbol>();
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (hub.Symbol is not INamedTypeSymbol hubType || !seen.Add(hubType))
            {
                continue;
            }

            var hasDispatch = hub.Operations.Any(o =>
                OnSession(o)
                && o.Shape != "push"
                && !(hub.Record is not null && o.Name == "Open" && o.Shape == "duplex")
            );
            var hasRecord = records.Any(r =>
                SymbolEqualityComparer.Default.Equals(r.HubType, hubType)
            );
            var hasPush = boundPushHubs.Contains(hubType, SymbolEqualityComparer.Default);
            if (!hasDispatch && !hasRecord && !hasPush)
            {
                continue;
            }

            if (hasDispatch || hasPush)
            {
                hubsToResolve.Add(hubType);
            }
            else
            {
                recordOnlyHubs.Add(hubType);
            }
        }

        hubsToResolve.AddRange(recordOnlyHubs);
        return hubsToResolve;
    }

    private static void WriteDiCreateScope(
        CodeWriter code,
        CatalogServiceInput service,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        IReadOnlyList<RecordAdapter> records,
        IReadOnlyList<INamedTypeSymbol> boundPushHubs,
        List<CatalogHubInput> boundSessionPushHubs,
        HubNames hubNames,
        bool useDiScopeFactory,
        bool hasHubOps
    )
    {
        var hubsToResolve = SelectHubsToResolve(service, records, boundPushHubs);

        code.Line(
            "/// <summary>Creates one session scope from the application's service provider (OT-SES-600). Single endpoints create a fresh scope per call. When the service declares session-scoped hubs, throws <see cref=\"global::System.InvalidOperationException\"/> if a session scope initializer is registered: use CreateScopeAsync, which gets the authenticated session context.</summary>"
        );
        code.Open(
            $"{access} static {S}.SessionHandlerScope CreateScope({Sys}.IServiceProvider services)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
        if (hubsToResolve.Count == 0 && useDiScopeFactory)
        {
            code.Line(
                "var serviceScopeFactory = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(services);"
            );
            code.Line("return CreateScope(serviceScopeFactory);");
            code.Close();
            return;
        }

        code.Line(
            "var scope = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(services);"
        );
        code.Open("try");
        code.Line("var provider = scope.ServiceProvider;");
        WriteRefuseSessionInitializers(code, "provider");
        var args = new List<string>();
        if (useDiScopeFactory)
        {
            code.Line(
                "var serviceScopeFactory = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(services);"
            );
            args.Add("serviceScopeFactory");
        }

        WriteHubResolutions(
            code,
            hubsToResolve,
            dispatchable,
            "provider",
            (hubType, _) => Ident(hubNames.Of(hubType)),
            (param, _) => param,
            args
        );

        var tail = hasHubOps
            ? "scope, hubServices: provider, hubOperationHooks: ResolveHubOperationHooks(provider)"
            : "scope";
        var call =
            args.Count == 0
                ? $"CreateScope({tail})"
                : $"CreateScope({string.Join(", ", args)}, {tail})";
        if (boundSessionPushHubs.Count == 0)
        {
            code.Line("return " + call + ";");
        }
        else
        {
            code.Line("var otCreated = " + call + ";");
            var attachExpr = WriteGroupManagerAttach(
                code,
                "provider",
                "otCreated",
                boundSessionPushHubs
            );
            code.Line(
                $"return new {S}.SessionHandlerScope(otCreated.Handler, otCreated.RecordHubs, otCreated.Owner, {attachExpr});"
            );
        }
        code.Close();
        code.Open("catch");
        code.Line("scope.DisposeAsync().AsTask().GetAwaiter().GetResult();");
        code.Line("throw;");
        code.Close();
        code.Close();
    }

    // Resolves the hubs, then their validators, from the provider, and appends the locals to args.
    private static void WriteHubResolutions(
        CodeWriter code,
        IReadOnlyList<INamedTypeSymbol> hubsToResolve,
        IReadOnlyList<SessionOp> dispatchable,
        string provider,
        Func<INamedTypeSymbol, int, string> hubLocal,
        Func<string, int, string> validatorLocal,
        List<string> args
    )
    {
        var hubIndex = 0;
        foreach (var hubType in hubsToResolve)
        {
            var local = hubLocal(hubType, hubIndex++);
            code.Line(
                $"var {local} = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{TypeName(hubType)}>({provider});"
            );
            args.Add(local);
        }

        var validatorIndex = 0;
        foreach (
            var (requestType, param) in ValidatorEntries(
                dispatchable.Where(o => o.Hub is not null),
                "Validator"
            )
        )
        {
            var local = validatorLocal(param, validatorIndex++);
            code.Line(
                $"var {local} = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{S}.IRequestValidator<{TypeName(requestType)}>>({provider});"
            );
            args.Add(local);
        }
    }

    private static void WriteRefuseSessionInitializers(CodeWriter code, string provider)
    {
        code.Open(
            $"if (global::System.Linq.Enumerable.Any(global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetServices<{S}.IOpenTransportSessionScopeInitializer>({provider})))"
        );
        code.Line(
            $"throw new {Sys}.InvalidOperationException(\"An IOpenTransportSessionScopeInitializer is registered, and CreateScope cannot run it. Use CreateScopeAsync.\");"
        );
        code.Close();
    }

    private static void WriteDiCreateScopeAsync(
        CodeWriter code,
        CatalogServiceInput service,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        IReadOnlyList<RecordAdapter> records,
        IReadOnlyList<INamedTypeSymbol> boundPushHubs,
        List<CatalogHubInput> boundSessionPushHubs,
        bool useDiScopeFactory,
        bool hasHubOps
    )
    {
        var hubsToResolve = SelectHubsToResolve(service, records, boundPushHubs);

        code.Line(
            "/// <summary>Creates one post-authentication session scope from the application's service provider (OT-SES-600), running session scope initializers before resolving hubs and validators when the service declares session-scoped hubs. Hubless single-endpoint services run <see cref=\"global::OpenTransport.Session.IOpenTransportCallScopeInitializer\"/> per call without allocating an empty session scope; non-DI factories do not run DI initializers.</summary>"
        );
        if (hubsToResolve.Count == 0 && useDiScopeFactory)
        {
            code.Open(
                $"{access} static {Tasks}.ValueTask<{S}.SessionHandlerScope> CreateScopeAsync({Sys}.IServiceProvider services, {S}.SessionScopeContext context, {Threading}.CancellationToken cancellationToken = default)"
            );
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(context);");
            code.Line(
                "var otServiceScopeFactory = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(services);"
            );
            code.Line(
                $"return new {Tasks}.ValueTask<{S}.SessionHandlerScope>(CreateScope(otServiceScopeFactory));"
            );
            code.Close();
            return;
        }

        code.Open(
            $"{access} static async {Tasks}.ValueTask<{S}.SessionHandlerScope> CreateScopeAsync({Sys}.IServiceProvider services, {S}.SessionScopeContext context, {Threading}.CancellationToken cancellationToken = default)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(context);");
        code.Line(
            "var otScope = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(services);"
        );
        code.Open("try");
        code.Line("var otProvider = otScope.ServiceProvider;");
        code.Line(
            $"var otInitializers = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{Coll}.IEnumerable<{S}.IOpenTransportSessionScopeInitializer>>(otProvider);"
        );
        code.Open("if (otInitializers is not null)");
        code.Open("foreach (var otInitializer in otInitializers)");
        code.Open("if (otInitializer is null)");
        code.Line("continue;");
        code.Close();
        code.Line(
            "await otInitializer.InitializeAsync(otProvider, context, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Close();

        var args = new List<string>();
        if (useDiScopeFactory)
        {
            code.Line(
                "var otServiceScopeFactory = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(services);"
            );
            args.Add("otServiceScopeFactory");
        }

        // Numbered locals: a hub or request named like a parameter cannot collide with them.
        WriteHubResolutions(
            code,
            hubsToResolve,
            dispatchable,
            "otProvider",
            (_, index) => $"otHub{index}",
            (_, index) => $"otValidator{index}",
            args
        );

        var tail = hasHubOps
            ? "otScope, hubServices: otProvider, hubOperationHooks: ResolveHubOperationHooks(otProvider)"
            : "otScope";
        var call =
            args.Count == 0
                ? $"CreateScope({tail})"
                : $"CreateScope({string.Join(", ", args)}, {tail})";
        code.Line("var otCreated = " + call + ";");
        var attachExpr = "otCreated.Attach";
        if (boundSessionPushHubs.Count > 0)
        {
            attachExpr = WriteGroupManagerAttach(
                code,
                "otProvider",
                "otCreated",
                boundSessionPushHubs
            );
        }

        code.Line(
            $"return new {S}.SessionHandlerScope(otCreated.Handler, otCreated.RecordHubs, otCreated.Owner, {attachExpr})"
        );
        code.Line("{");
        code.Indented(() =>
        {
            code.Open("OnCredentialRefreshed = async (refreshContext, ct) =>");
            code.Line(
                $"var otRefreshInitializers = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{Coll}.IEnumerable<{S}.IOpenTransportSessionScopeInitializer>>(otProvider);"
            );
            code.Open("if (otRefreshInitializers is null)");
            code.Line("return;");
            code.Close();
            code.Open("foreach (var otRefreshInitializer in otRefreshInitializers)");
            code.Open("if (otRefreshInitializer is null)");
            code.Line("continue;");
            code.Close();
            code.Line(
                "await otRefreshInitializer.OnCredentialRefreshedAsync(otProvider, refreshContext, ct).ConfigureAwait(false);"
            );
            code.Close();
            code.Close();
        });
        code.Line("};");
        code.Close();
        code.Open("catch");
        code.Line("await otScope.DisposeAsync().ConfigureAwait(false);");
        code.Line("throw;");
        code.Close();
        code.Close();
    }

    private static void WriteResolveHubOperationHooks(CodeWriter code)
    {
        code.Open(
            $"private static {S}.IOpenTransportHubOperationHook[]? ResolveHubOperationHooks({Sys}.IServiceProvider provider)"
        );
        code.Line(
            $"var otHooks = global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<{Coll}.IEnumerable<{S}.IOpenTransportHubOperationHook>>(provider);"
        );
        code.Open("if (otHooks is null)");
        code.Line("return null;");
        code.Close();
        code.Line($"{Coll}.List<{S}.IOpenTransportHubOperationHook>? list = null;");
        code.Open("foreach (var otHook in otHooks)");
        code.Line("list ??= [];");
        code.Line("list.Add(otHook);");
        code.Close();
        code.Line("return list is null ? null : list.ToArray();");
        code.Close();
    }

    private static void WritePushHelpers(
        CodeWriter code,
        CatalogHubInput hub,
        string access,
        Func<CatalogOperationInput, string> keyExpression
    )
    {
        foreach (var op in hub.Operations.Where(o => o.Shape == "push" && OnSession(o)))
        {
            var payloadType = TypeName(
                op.Response
                    ?? throw new InvalidOperationException(
                        "A push operation carries a payload type."
                    )
            );
            code.Line($"/// <summary>Queues the <c>{op.Name}</c> push (OT-SES-611).</summary>");
            code.Open(
                $"{access} static {Tasks}.ValueTask<{S}.ClientPushResult> {PushMethodName(hub.Id, op.Name)}({S}.SessionServer server, {payloadType} value, {Threading}.CancellationToken cancellationToken)"
            );
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(server);");
            code.Line($"{payloadType} captured = value;");
            code.Line(
                $"return server.PushAsync({keyExpression(op)}, (codec, output) => Write(codec, output, captured), cancellationToken);"
            );
            code.Close();
        }
    }

    // Unique per namespace across the run: a nested A.BHub and a top-level A_BHub flatten to one name.
    private static Dictionary<INamedTypeSymbol, string> PushHelperNames(
        IReadOnlyList<CatalogServiceInput> contributors
    )
    {
        var names = new Dictionary<INamedTypeSymbol, string>(SymbolEqualityComparer.Default);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (
            var type in PushHubs(contributors)
                .Select(p => p.Type)
                .OrderBy(ServerCatalogGenerator.MetadataName, StringComparer.Ordinal)
        )
        {
            var name = type.Name;
            for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
            {
                name = outer.Name + "_" + name;
            }

            name += "OpenTransportPush";
            var candidate = name;
            for (var i = 1; !used.Add(NamespaceOf(type) + "." + candidate); i++)
            {
                candidate = name + "_" + i.ToString(CultureInfo.InvariantCulture);
            }

            names[type] = candidate;
        }

        return names;
    }

    // A contributor has no bindings: its pushes carry the composed path of the service as it was when it was built.
    private static string ContributorPushText(
        CatalogServiceInput service,
        CatalogHubInput hub,
        string helperName
    )
    {
        var code = new CodeWriter();
        code.Line($"/// <summary>The push bodies of hub <c>{hub.Id}</c>.</summary>");
        code.Open($"internal static class {helperName}");
        WritePushHelpers(
            code,
            hub,
            "internal",
            op => Quote(CatalogPath.Join(service.Pattern, hub.Pattern, op.Pattern))
        );
        WireHelpers(
            code,
            DistinctTypes(
                hub.Operations.Where(o => o.Shape == "push")
                    .Select(o => o.Response)
                    .OfType<ITypeSymbol>()
            ),
            service.SharedNames
        );
        code.Close();
        return code.ToString();
    }

    private static string PushPartialText(
        string helperClass,
        CatalogHubInput hub,
        INamedTypeSymbol hubType
    )
    {
        var code = new CodeWriter();
        var containers = new Stack<INamedTypeSymbol>();
        for (var outer = hubType.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            containers.Push(outer);
        }

        var depth = containers.Count;
        while (containers.Count > 0)
        {
            var container = containers.Pop();
            code.Open($"partial {Keyword(container)} {Ident(container.Name)}");
        }

        code.Open($"partial {Keyword(hubType)} {Ident(hubType.Name)} : {S}.IOpenTransportPushHub");
        code.Line($"private {S}.SessionServer? _openTransportSession;");
        code.Open(
            $"void {S}.IOpenTransportPushHub.BindOpenTransportSession({S}.SessionServer server)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(server);");
        code.Line("_openTransportSession = server;");
        code.Close();
        foreach (var push in hub.Operations.Where(o => o.Shape == "push" && OnSession(o)))
        {
            if (
                push.Symbol is not IMethodSymbol method
                || !method.IsPartialDefinition
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, hubType)
            )
            {
                continue;
            }

            // The path parameters come first, then the payload, then an optional CancellationToken.
            var parameters = string.Join(
                ", ",
                method.Parameters.Select(p =>
                    p.Type.ToDisplayString(AnnotatedTypeFormat) + " " + Ident(p.Name)
                )
            );
            var payload = Ident(method.Parameters[push.Parameters.Count].Name);
            var cancellation =
                method.Parameters.Length > push.Parameters.Count + 1
                    ? Ident(method.Parameters[method.Parameters.Length - 1].Name)
                    : "default";
            code.Open(
                $"public partial async {Tasks}.ValueTask<{S}.ClientPushResult> {Ident(method.Name)}({parameters})"
            );
            code.Line("var session = _openTransportSession;");
            code.Open("if (session is null)");
            code.Line(
                $"throw new {Sys}.InvalidOperationException(\"The hub is not bound to a session.\");"
            );
            code.Close();
            code.Line(
                $"return await {helperClass}.{PushMethodName(hub.Id, push.Name)}(session, {payload}, {cancellation}).ConfigureAwait(false);"
            );
            code.Close();
        }

        code.Close();
        for (var i = 0; i < depth; i++)
        {
            code.Close();
        }

        return code.ToString();
    }

    private static readonly SymbolDisplayFormat AnnotatedTypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
        );

    private static string Keyword(INamedTypeSymbol type) =>
        type.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => type.IsRecord ? "record struct" : "struct",
            _ => type.IsRecord ? "record" : "class",
        };

    private static string RecordHubText(
        string catalogName,
        string adapterName,
        string access,
        CatalogHubInput hub,
        INamedTypeSymbol handlerInterface,
        string openConstant,
        ICollection<string> shared
    )
    {
        var requestType = TypeName(handlerInterface.TypeArguments[0]);
        var responseType = TypeName(handlerInterface.TypeArguments[1]);
        var handlerType = TypeName(handlerInterface);
        var code = new CodeWriter();
        code.Line(
            "/// <summary>The typed record hub adapter. The session still owns framing; this type encodes and decodes the catalog types.</summary>"
        );
        code.Open($"{access} sealed class {adapterName} : {S}.IRecordHub");
        code.Line($"private readonly {handlerType} _handler;");
        code.Line(
            "/// <summary>Adapts an authored record handler to the session record hub.</summary>"
        );
        code.Open($"public {adapterName}({handlerType} handler)");
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(handler);");
        code.Line("_handler = handler;");
        code.Close();
        code.Line("/// <summary>The composed path of the record Open operation.</summary>");
        code.Line($"public string OperationKey => {catalogName}.{openConstant};");
        code.Open(
            $"public async {Tasks}.ValueTask<{S}.RecordOpenResult> OpenAsync({Sys}.Guid? id, {S}.SessionPrincipal principal, {S}.SessionCodecKind codec, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line(
            "var opened = await _handler.OpenAsync(id, principal, cancellationToken).ConfigureAwait(false);"
        );
        code.Open($"if (opened.Kind == {S}.RecordOpenKind.NotFound)");
        code.Line($"return {S}.RecordOpenResult.NotFound();");
        code.Close();
        code.Open($"if (opened.Kind == {S}.RecordOpenKind.Forbidden)");
        code.Line($"return {S}.RecordOpenResult.Forbidden();");
        code.Close();
        code.Line("var payload = Encode(opened.Value!, codec);");
        code.Line($"return {S}.RecordOpenResult.Opened(opened.Id, payload);");
        code.Close();
        code.Open(
            $"public async {Tasks}.ValueTask<{S}.RecordApplyResult> ApplyAsync({Sys}.Guid id, {Sys}.ReadOnlyMemory<byte> message, {S}.SessionPrincipal principal, {S}.SessionCodecKind codec, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{requestType}? patch;");
        code.Line("var patchReason = ReadPatch(codec, message.Span, out patch);");
        code.Open($"if (patchReason != {Ser}.WireReason.None)");
        code.Line($"return {S}.RecordApplyResult.InvalidPatch(patchReason);");
        code.Close();
        code.Open("if (patch is null)");
        code.Line($"return {S}.RecordApplyResult.Fault({S}.ProblemCodes.InternalError);");
        code.Close();
        code.Line(
            "var applied = await _handler.ApplyAsync(id, patch, principal, cancellationToken).ConfigureAwait(false);"
        );
        code.Open($"if (applied.Kind == {S}.RecordApplyKind.Fault)");
        code.Line($"return {S}.RecordApplyResult.Fault(applied.Problem!);");
        code.Close();
        code.Open($"if (applied.Kind == {S}.RecordApplyKind.Gone)");
        code.Open("if (applied.Value is null)");
        code.Line($"return {S}.RecordApplyResult.Gone({Sys}.ReadOnlyMemory<byte>.Empty);");
        code.Close();
        code.Line("return " + S + ".RecordApplyResult.Gone(Encode(applied.Value, codec));");
        code.Close();
        code.Line("var encoded = Encode(applied.Value!, codec);");
        code.Open($"if (applied.Kind == {S}.RecordApplyKind.InBand)");
        code.Line($"return {S}.RecordApplyResult.InBand(encoded);");
        code.Close();
        code.Line($"return {S}.RecordApplyResult.Snapshot(encoded);");
        code.Close();
        code.Open($"public bool MayRead({Sys}.Guid id, {S}.SessionPrincipal principal)");
        code.Line("return _handler.MayRead(id, principal);");
        code.Close();
        code.Open(
            $"private static {Sys}.ReadOnlyMemory<byte> Encode({responseType} record, {S}.SessionCodecKind codec)"
        );
        code.Line($"var buffer = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line("var otWriteReason = WriteRecord(codec, buffer, record);");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line($"throw new {S}.WireEncodeException(otWriteReason);");
        code.Close();
        code.Line("return buffer.WrittenMemory.ToArray();");
        code.Close();
        WriteNamedPair(
            code,
            "WriteRecord",
            "ReadPatch",
            hub.Record!.RecordType,
            hub.Record.PatchType,
            responseType,
            requestType,
            shared
        );
        code.Close();
        return code.ToString();
    }

    private static void WriteNamedPair(
        CodeWriter code,
        string writeName,
        string readName,
        ITypeSymbol writeType,
        ITypeSymbol readType,
        string writeCSharp,
        string readCSharp,
        ICollection<string> shared
    )
    {
        WriteCodecWrite(code, writeName, writeType, writeCSharp, shared);
        WriteCodecRead(code, readName, readType, readCSharp + "?", shared);
    }
}
