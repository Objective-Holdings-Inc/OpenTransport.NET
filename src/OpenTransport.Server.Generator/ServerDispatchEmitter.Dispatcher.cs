using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

internal static partial class ServerDispatchEmitter
{
    private const string DiExtensions =
        "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
    private const string ScopeFactoryType =
        "global::Microsoft.Extensions.DependencyInjection.IServiceScopeFactory";

    private static string DispatcherText(
        CatalogServiceInput service,
        string catalogName,
        string dispatcherName,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        HubNames hubNames,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        DiSymbols di
    )
    {
        var code = new CodeWriter();
        var fields = new List<HandlerField>();
        var singleOps = dispatchable
            .Where(o => o.Hub is null)
            .OrderBy(o => o.Constant, StringComparer.Ordinal)
            .ToList();
        var hasSingleOps = singleOps.Count > 0;
        var useDiScopeFactory = hasSingleOps && di.HasDiScopeFactory;
        var useFactoryFallback = hasSingleOps && !useDiScopeFactory;
        if (useDiScopeFactory)
        {
            fields.Add(
                new HandlerField(ScopeFactoryType, "_serviceScopeFactory", "serviceScopeFactory")
            );
        }
        else if (useFactoryFallback)
        {
            foreach (var op in singleOps)
            {
                var endpointType = TypeName(HandlerTypeOf(op));
                var param = Ident(Camel(op.Constant) + "Factory");
                fields.Add(
                    new HandlerField(
                        $"{Sys}.Func<{endpointType}>",
                        "_" + param.TrimStart('@'),
                        param
                    )
                );
            }
        }

        var sequentialHubGates = new Dictionary<INamedTypeSymbol, string>(
            SymbolEqualityComparer.Default
        );
        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (dispatchable.All(o => o.Hub != hub) || hub.Symbol is not INamedTypeSymbol hubType)
            {
                continue;
            }

            fields.Add(HandlerField.Of(hubType, hubNames.Of(hubType)));
            if (
                UsesSequentialUnaryCalls(hub)
                && dispatchable.Any(o => o.Hub == hub && o.Operation.Shape == "unary")
            )
            {
                sequentialHubGates[hubType] = "_" + hubNames.Of(hubType) + "UnaryGate";
            }
        }

        var validators = new List<HandlerField>();
        foreach (
            var (requestType, param) in ValidatorEntries(
                dispatchable.Where(o => o.Hub is not null),
                "Validator"
            )
        )
        {
            var typeName = $"{S}.IRequestValidator<{TypeName(requestType)}>";
            validators.Add(
                new HandlerField(typeName + "?", "_" + param.TrimStart('@'), param, requestType)
            );
        }

        var singleValidatorFactories = new List<HandlerField>();
        if (useFactoryFallback)
        {
            foreach (var (requestType, param) in ValidatorEntries(singleOps, "ValidatorFactory"))
            {
                var typeName = $"{Sys}.Func<{S}.IRequestValidator<{TypeName(requestType)}>>";
                singleValidatorFactories.Add(
                    new HandlerField(typeName + "?", "_" + param.TrimStart('@'), param, requestType)
                );
            }
        }

        var optionalFields = validators.Concat(singleValidatorFactories).ToList();
        var hasHubOps = dispatchable.Any(o => o.Hub is not null);
        var hasSequentialHubUnary = sequentialHubGates.Count > 0;
        var hookParamDecls = hasHubOps
            ? new[]
            {
                $"{Sys}.IServiceProvider? hubServices = null",
                $"{Coll}.IReadOnlyList<{S}.IOpenTransportHubOperationHook>? hubOperationHooks = null",
            }
            : [];

        code.Line(
            "/// <summary>Dispatches accepted calls to the authored handlers. No reflection.</summary>"
        );
        code.Open($"{access} sealed class {dispatcherName} : {S}.IOperationHandler");
        foreach (var field in fields)
        {
            code.Line($"private readonly {field.Type} {field.Name};");
        }

        foreach (var field in optionalFields)
        {
            code.Line($"private readonly {field.Type} {field.Name};");
        }

        if (hasHubOps)
        {
            code.Line($"private readonly {Sys}.IServiceProvider? _hubServices;");
            code.Line(
                $"private readonly {Coll}.IReadOnlyList<{S}.IOpenTransportHubOperationHook>? _hubOperationHooks;"
            );
        }

        foreach (
            var gateField in sequentialHubGates.Values.OrderBy(
                static n => n,
                StringComparer.Ordinal
            )
        )
        {
            code.Line($"private readonly {Threading}.SemaphoreSlim {gateField} = new(1, 1);");
        }

        var ctorParams = string.Join(
            ", ",
            fields
                .Select(f => $"{f.Type} {f.Param}")
                .Concat(optionalFields.Select(f => $"{f.Type} {f.Param} = null"))
                .Concat(hookParamDecls)
        );
        code.Line("/// <summary>Binds the authored handlers this dispatcher calls.</summary>");
        code.Open($"public {dispatcherName}({ctorParams})");
        foreach (var field in fields)
        {
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({field.Param});");
            code.Line($"{field.Name} = {field.Param};");
        }

        foreach (var field in optionalFields)
        {
            code.Line($"{field.Name} = {field.Param};");
        }

        if (hasHubOps)
        {
            code.Open("if (hubOperationHooks is { Count: > 0 })");
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(hubServices);");
            code.Open("for (var otIndex = 0; otIndex < hubOperationHooks.Count; otIndex++)");
            code.Open("if (hubOperationHooks[otIndex] is null)");
            code.Line(
                $"throw new {Sys}.ArgumentException(\"Hub operation hook list cannot contain null entries.\", nameof(hubOperationHooks));"
            );
            code.Close();
            code.Close();
            code.Line("_hubServices = hubServices;");
            code.Line("_hubOperationHooks = hubOperationHooks;");
            code.Close();
        }

        code.Close();
        code.Line(
            "/// <summary>Dispatches one accepted call to the matching handler method.</summary>"
        );
        code.Open(
            $"public async {Tasks}.ValueTask HandleAsync({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(operation);");
        foreach (var op in dispatchable.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            code.Open($"if (operation.Operation.Key == {catalogName}.{op.Constant})");
            code.Line(
                $"await Handle{op.Constant}Async(operation, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
        }

        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.UnknownOperation, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        foreach (var op in dispatchable.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            var unaryGateField =
                op.Hub?.Symbol is INamedTypeSymbol opHubType
                && sequentialHubGates.TryGetValue(opHubType, out var gate)
                    ? gate
                    : null;
            HandleMethod(
                code,
                op,
                hubNames,
                validators,
                singleValidatorFactories,
                callContext,
                cancellationToken,
                useDiScopeFactory,
                unaryGateField
            );
        }

        if (hasHubOps)
        {
            EmitRunHubOperationHooks(code, includeDeferred: hasSequentialHubUnary);
        }

        if (useDiScopeFactory)
        {
            EmitInitializeSingleScope(code);
        }
        else if (useFactoryFallback)
        {
            code.Open(
                $"private static async {Tasks}.ValueTask DisposeEndpointAsync(object endpoint)"
            );
            code.Open($"if (endpoint is {Sys}.IAsyncDisposable asyncDisposable)");
            code.Line("await asyncDisposable.DisposeAsync().ConfigureAwait(false);");
            code.Close();
            code.Open($"else if (endpoint is {Sys}.IDisposable disposable)");
            code.Line("disposable.Dispose();");
            code.Close();
            code.Close();
        }

        FrameHelpers(code);
        WireHelpers(code, TypesOf(dispatchable), service.SharedNames);
        code.Close();
        return code.ToString();
    }

    private static void HandleMethod(
        CodeWriter code,
        SessionOp op,
        HubNames hubNames,
        IReadOnlyList<HandlerField> validators,
        IReadOnlyList<HandlerField> singleValidatorFactories,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        bool useDiScopeFactory,
        string? unaryGateField
    )
    {
        var method = (IMethodSymbol)op.Operation.Symbol!;
        if (op.Hub is null)
        {
            HandleSingleMethod(
                code,
                op,
                method,
                singleValidatorFactories,
                callContext,
                cancellationToken,
                useDiScopeFactory
            );
            return;
        }

        var hubType = (INamedTypeSymbol)op.Hub.Symbol!;
        var stub = InvokeReceiver("_" + hubNames.Of(hubType), method, hubType);
        code.Open(
            $"private async {Tasks}.ValueTask Handle{op.Constant}Async({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        for (var i = 0; i < op.Operation.Parameters.Count; i++)
        {
            var p = op.Operation.Parameters[i];
            var info = RequireSlot(p.Type, op.IsRecordOpen);
            code.Line(
                $"var {Ident(p.Name)}Slot = operation.Open.Parameters[{i.ToString(CultureInfo.InvariantCulture)}].Value;"
            );
            ReadSlot(code, Ident(p.Name), info);
        }

        switch (op.Operation.Shape)
        {
            case "unary":
                UnaryHandle(
                    code,
                    op,
                    stub,
                    method,
                    validators,
                    callContext,
                    cancellationToken,
                    unaryGateField
                );
                break;
            case "server-stream":
                ServerStreamHandle(
                    code,
                    op,
                    stub,
                    method,
                    validators,
                    callContext,
                    cancellationToken
                );
                break;
            case "client-stream":
                ClientStreamHandle(
                    code,
                    op,
                    stub,
                    method,
                    validators,
                    callContext,
                    cancellationToken
                );
                break;
            case "duplex":
                DuplexHandle(code, op, stub, method, validators, callContext, cancellationToken);
                break;
            case "file-download":
                FileDownloadHandle(
                    code,
                    op,
                    stub,
                    method,
                    validators,
                    callContext,
                    cancellationToken
                );
                break;
            case "file-upload":
                FileUploadHandle(
                    code,
                    op,
                    stub,
                    method,
                    validators,
                    callContext,
                    cancellationToken
                );
                break;
            default:
                break;
        }

        code.Close();
    }

    private static void HandleSingleMethod(
        CodeWriter code,
        SessionOp op,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> singleValidatorFactories,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        bool useDiScopeFactory
    )
    {
        var endpointType = TypeName(HandlerTypeOf(op));
        var factoryField = "_" + Ident(Camel(op.Constant) + "Factory").TrimStart('@');
        var validatorFactory =
            !useDiScopeFactory && op.Operation.Request is not null
                ? singleValidatorFactories.FirstOrDefault(v =>
                    v.RequestType is not null
                    && SymbolEqualityComparer.Default.Equals(v.RequestType, op.Operation.Request)
                )
                : null;
        code.Open(
            $"private async {Tasks}.ValueTask Handle{op.Constant}Async({S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        for (var i = 0; i < op.Operation.Parameters.Count; i++)
        {
            var p = op.Operation.Parameters[i];
            var info = RequireSlot(p.Type, op.IsRecordOpen);
            code.Line(
                $"var {Ident(p.Name)}Slot = operation.Open.Parameters[{i.ToString(CultureInfo.InvariantCulture)}].Value;"
            );
            ReadSlot(code, Ident(p.Name), info);
        }

        switch (op.Operation.Shape)
        {
            case "unary":
            {
                var expect = op.Operation.Request is not null;
                code.Line(
                    $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
                );
                code.Open("if (requestBytes is null)");
                code.Line("return;");
                code.Close();
                if (expect)
                {
                    DecodeRequest(code, op.Operation.Request!);
                }

                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (expect)
                {
                    if (useDiScopeFactory)
                    {
                        ResolveAndValidateScoped(
                            code,
                            "request",
                            op.Operation.Request!,
                            "cancellationToken",
                            "return;"
                        );
                    }
                    else if (validatorFactory is not null)
                    {
                        InvokeAndValidateFactory(
                            code,
                            "request",
                            validatorFactory,
                            "cancellationToken",
                            "return;"
                        );
                    }
                }

                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Line(
                    $"var response = await otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
                );
                code.Open("if (operation.ServerEnded)");
                code.Line("return;");
                code.Close();
                WriteResponse(code, "response");
                CloseSingleScope(code, useDiScopeFactory, validatorFactory is not null);
                break;
            }
            case "file-download":
            {
                var expect = op.Operation.Request is not null;
                code.Line(
                    $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
                );
                code.Open("if (requestBytes is null)");
                code.Line("return;");
                code.Close();
                if (expect)
                {
                    DecodeRequest(code, op.Operation.Request!);
                }

                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (expect)
                {
                    if (useDiScopeFactory)
                    {
                        ResolveAndValidateScoped(
                            code,
                            "request",
                            op.Operation.Request!,
                            "cancellationToken",
                            "return;"
                        );
                    }
                    else if (validatorFactory is not null)
                    {
                        InvokeAndValidateFactory(
                            code,
                            "request",
                            validatorFactory,
                            "cancellationToken",
                            "return;"
                        );
                    }
                }

                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Line(
                    $"var fileResult = await otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
                );
                // WriteDownloadAsync releases the chunk source of a call that ended while the handler ran.
                code.Line(
                    $"await {S}.SessionFileStream.WriteDownloadAsync(operation, fileResult, operation.FileMessageLimitBytes, cancellationToken).ConfigureAwait(false);"
                );
                CloseSingleScope(code, useDiScopeFactory, validatorFactory is not null);
                break;
            }
            case "file-upload":
            {
                WriteSessionFileUploadIncoming(code, op);
                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (op.Operation.Request is not null)
                {
                    if (useDiScopeFactory)
                    {
                        ResolveAndValidateScoped(
                            code,
                            "request",
                            op.Operation.Request!,
                            "cancellationToken",
                            "return;"
                        );
                    }
                    else if (validatorFactory is not null)
                    {
                        InvokeAndValidateFactory(
                            code,
                            "request",
                            validatorFactory,
                            "cancellationToken",
                            "return;"
                        );
                    }
                }

                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Line(
                    $"var response = await otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
                );
                code.Open("if (incomingFault || operation.ServerEnded)");
                code.Line("return;");
                code.Close();
                code.Open("if (!sawEnd)");
                code.Open(
                    $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Parts(cancellationToken), false))"
                );
                code.Close();
                code.Open("if (incomingFault || !sawEnd || operation.ServerEnded)");
                code.Line("return;");
                code.Close();
                code.Close();
                WriteResponse(code, "response");
                CloseSingleScope(
                    code,
                    useDiScopeFactory,
                    validatorFactory is not null,
                    hasIncomingFault: true,
                    hasPendingRead: true
                );
                break;
            }
            case "server-stream":
            {
                code.Line(
                    "var requestBytes = await DrainUnaryAsync(operation, true, cancellationToken).ConfigureAwait(false);"
                );
                code.Open("if (requestBytes is null)");
                code.Line("return;");
                code.Close();
                DecodeRequest(code, op.Operation.Request!);
                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (useDiScopeFactory)
                {
                    ResolveAndValidateScoped(
                        code,
                        "request",
                        op.Operation.Request!,
                        "cancellationToken",
                        "return;"
                    );
                }
                else if (validatorFactory is not null)
                {
                    InvokeAndValidateFactory(
                        code,
                        "request",
                        validatorFactory,
                        "cancellationToken",
                        "return;"
                    );
                }

                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Open(
                    $"await foreach (var item in {AsyncEnum}.ConfigureAwait(otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}), false))"
                );
                WriteItem(code, "item");
                code.Close();
                code.Open("if (!operation.ServerEnded)");
                code.Line(
                    "await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);"
                );
                code.Close();
                CloseSingleScope(code, useDiScopeFactory, validatorFactory is not null);
                break;
            }
            case "client-stream":
            {
                var requestType = TypeName(op.Operation.Request!);
                code.Line("var incomingFault = false;");
                code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
                code.Line("var sawEnd = false;");
                code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (useDiScopeFactory)
                {
                    code.Line(
                        $"var otValidator = {DiExtensions}.GetService<{S}.IRequestValidator<{requestType}>>(otServices);"
                    );
                }
                else if (validatorFactory is not null)
                {
                    code.Open($"if ({validatorFactory.Name} is not null)");
                    code.Line($"otValidator = {validatorFactory.Name}();");
                    code.Close();
                }

                EmitStreamIncoming(
                    code,
                    requestType,
                    useDiScopeFactory || validatorFactory is not null ? "otValidator" : null
                );
                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Line(
                    $"var response = await otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
                );
                code.Open("if (incomingFault || operation.ServerEnded)");
                code.Line("return;");
                code.Close();
                code.Open("if (!sawEnd)");
                code.Open(
                    $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Incoming(cancellationToken), false))"
                );
                code.Close();
                code.Open("if (incomingFault || !sawEnd || operation.ServerEnded)");
                code.Line("return;");
                code.Close();
                code.Close();
                WriteResponse(code, "response");
                CloseSingleScope(
                    code,
                    useDiScopeFactory,
                    validatorFactory is not null,
                    hasIncomingFault: true,
                    hasPendingRead: true
                );
                break;
            }
            case "duplex":
            {
                var requestType = TypeName(op.Operation.Request!);
                code.Line("var incomingFault = false;");
                code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
                code.Line("var sawEnd = false;");
                code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
                OpenSingleScope(
                    code,
                    useDiScopeFactory,
                    endpointType,
                    validatorFactory?.RequestType
                );
                if (useDiScopeFactory)
                {
                    code.Line(
                        $"var otValidator = {DiExtensions}.GetService<{S}.IRequestValidator<{requestType}>>(otServices);"
                    );
                }
                else if (validatorFactory is not null)
                {
                    code.Open($"if ({validatorFactory.Name} is not null)");
                    code.Line($"otValidator = {validatorFactory.Name}();");
                    code.Close();
                }

                EmitStreamIncoming(
                    code,
                    requestType,
                    useDiScopeFactory || validatorFactory is not null ? "otValidator" : null
                );
                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                if (!useDiScopeFactory)
                {
                    WriteCallContext(code);
                }

                ReturnIfInputWithheld(code);
                code.Open(
                    $"await foreach (var item in {AsyncEnum}.ConfigureAwait(otEndpoint.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}), false))"
                );
                WriteItem(code, "item");
                code.Close();
                code.Open("if (!incomingFault && !operation.ServerEnded)");
                code.Line(
                    "await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);"
                );
                code.Close();
                CloseSingleScope(
                    code,
                    useDiScopeFactory,
                    validatorFactory is not null,
                    hasIncomingFault: true,
                    hasPendingRead: true
                );
                break;
            }
            default:
                break;
        }

        code.Close();
    }

    private static void OpenSingleScope(
        CodeWriter code,
        bool useDiScopeFactory,
        string endpointType,
        ITypeSymbol? validatorRequest
    )
    {
        if (useDiScopeFactory)
        {
            code.Line($"var otScope = {DiExtensions}.CreateAsyncScope(_serviceScopeFactory);");
            code.Open("try");
            code.Line("var otServices = otScope.ServiceProvider;");
            WriteCallContext(code);
            code.Open(
                "if (!await InitializeSingleScopeAsync(otServices, callContext, operation, cancellationToken).ConfigureAwait(false))"
            );
            code.Line("return;");
            code.Close();
            code.Open("try");
            return;
        }

        code.Line($"{endpointType}? otEndpoint = null;");
        if (validatorRequest is not null)
        {
            code.Line($"{S}.IRequestValidator<{TypeName(validatorRequest)}>? otValidator = null;");
        }

        code.Open("try");
    }

    private static void EmitInitializeSingleScope(CodeWriter code)
    {
        code.Open(
            $"private static async {Tasks}.ValueTask<bool> InitializeSingleScopeAsync({Sys}.IServiceProvider services, {S}.CallContext callContext, {S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        // The resolution is inside the try: it runs the initializers' constructors.
        code.Open("try");
        code.Line(
            $"var otInitializers = {DiExtensions}.GetService<{Coll}.IEnumerable<{S}.IOpenTransportCallScopeInitializer>>(services);"
        );
        code.Open("if (otInitializers is null)");
        code.Line("return true;");
        code.Close();
        code.Open("foreach (var otInitializer in otInitializers)");
        code.Open("if (otInitializer is null)");
        code.Line("continue;");
        code.Close();
        code.Line(
            "await otInitializer.InitializeAsync(services, callContext, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("return true;");
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line(
            "await operation.WriteCallScopeInitializerFailureAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return false;");
        code.Close();
        code.Close();
    }

    private static void ResolveSingleEndpoint(
        CodeWriter code,
        bool useDiScopeFactory,
        string endpointType,
        string factoryField
    )
    {
        if (useDiScopeFactory)
        {
            code.Line(
                $"var otEndpoint = {DiExtensions}.GetRequiredService<{endpointType}>(otServices);"
            );
            return;
        }

        code.Line($"otEndpoint = {factoryField}();");
    }

    private static void CloseSingleScope(
        CodeWriter code,
        bool useDiScopeFactory,
        bool hasNonDiValidator,
        bool hasIncomingFault = false,
        bool hasPendingRead = false
    )
    {
        code.Close();
        StubFaults(code, hasIncomingFault);
        if (useDiScopeFactory)
        {
            code.Close();
            code.Open("finally");
            if (hasPendingRead)
            {
                EmitObservePendingRead(code);
            }

            code.Line("await otScope.DisposeAsync().ConfigureAwait(false);");
            code.Close();
            return;
        }

        code.Open("finally");
        if (hasPendingRead)
        {
            EmitObservePendingRead(code);
        }

        if (hasNonDiValidator)
        {
            code.Open("try");
            code.Open("if (otEndpoint is not null)");
            code.Line("await DisposeEndpointAsync(otEndpoint).ConfigureAwait(false);");
            code.Close();
            code.Close();
            code.Open("finally");
            code.Open("if (otValidator is not null)");
            code.Line("await DisposeEndpointAsync(otValidator).ConfigureAwait(false);");
            code.Close();
            code.Close();
        }
        else
        {
            code.Open("if (otEndpoint is not null)");
            code.Line("await DisposeEndpointAsync(otEndpoint).ConfigureAwait(false);");
            code.Close();
        }

        code.Close();
    }

    private static void InvokeAndValidateFactory(
        CodeWriter code,
        string expr,
        HandlerField validatorFactory,
        string cancellation,
        params string[] onFail
    )
    {
        code.Open($"if ({validatorFactory.Name} is not null)");
        code.Line($"otValidator = {validatorFactory.Name}();");
        code.Open("if (otValidator is not null)");
        code.Line(
            $"var otValidationErrors = await otValidator.ValidateAsync({expr}, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (otValidationErrors is { Count: > 0 })");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: otValidationErrors), {cancellation}).ConfigureAwait(false);"
        );
        foreach (var line in onFail)
        {
            code.Line(line);
        }

        code.Close();
        code.Close();
        code.Close();
    }

    private static void ResolveAndValidateScoped(
        CodeWriter code,
        string expr,
        ITypeSymbol request,
        string cancellation,
        params string[] onFail
    )
    {
        var requestType = TypeName(request);
        code.Line(
            $"var otValidator = {DiExtensions}.GetService<{S}.IRequestValidator<{requestType}>>(otServices);"
        );
        code.Open("if (otValidator is not null)");
        code.Line(
            $"var otValidationErrors = await otValidator.ValidateAsync({expr}, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (otValidationErrors is { Count: > 0 })");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: otValidationErrors), {cancellation}).ConfigureAwait(false);"
        );
        foreach (var line in onFail)
        {
            code.Line(line);
        }

        code.Close();
        code.Close();
    }

    private static bool UsesSequentialUnaryCalls(CatalogHubInput hub)
    {
        if (hub.Symbol is not INamedTypeSymbol hubType)
        {
            return false;
        }

        foreach (var attr in hubType.GetAttributes())
        {
            if (
                attr.AttributeClass?.ToDisplayString()
                != "OpenTransport.Session.OpenTransportHubAttribute"
            )
            {
                continue;
            }

            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "SequentialUnaryCalls" && named.Value.Value is bool flag)
                {
                    return flag;
                }
            }
        }

        return false;
    }

    private static void UnaryHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        string? unaryGateField
    )
    {
        var expect = op.Operation.Request is not null;
        code.Line(
            $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        if (unaryGateField is null)
        {
            if (expect)
            {
                DecodeRequest(code, op.Operation.Request!);
                ValidateValue(
                    code,
                    "request",
                    op.Operation.Request!,
                    validators,
                    "cancellationToken",
                    "return;"
                );
            }

            WriteCallContext(code);
            EmitInvokeHubOperationHooks(code);
            code.Open("try");
            ReturnIfInputWithheld(code);
            code.Line(
                $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
            );
            code.Open("if (operation.ServerEnded)");
            code.Line("return;");
            code.Close();
            WriteResponse(code, "response");
            code.Close();
            StubFaults(code);
            return;
        }

        // Hold the raw request bytes in the session byte budget while queued (OT-SES-353);
        // decode, validate, run hooks and handler, and encode the response under the gate, then
        // release the gate before writing MESSAGE/END or PROBLEM so a non-reading peer cannot stall it.
        code.Line($"{Sys}.ReadOnlyMemory<byte> otResponsePayload = default;");
        code.Line("var otHasResponse = false;");
        if (expect)
        {
            code.Line($"{S}.Problem? otDeferredProblem = null;");
        }

        code.Line($"{Sys}.Exception? otDeferredHookException = null;");
        code.Line($"{Sys}.Exception? otDeferredException = null;");
        code.Line(
            $"await {unaryGateField}.WaitAsync(operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Open("try");
        code.Open("try");
        if (expect)
        {
            var requestType = TypeName(op.Operation.Request!);
            code.Line($"{requestType} request;");
            code.Line("var requestReason = Read(operation.Codec, requestBytes, out request);");
            code.Line(
                "operation.ReleaseRetained((int)(requestBytes.Length + 64 * CountValues(operation.Codec, requestBytes)));"
            );
            code.Open($"if (requestReason != {Ser}.WireReason.None)");
            code.Line(
                $"otDeferredProblem = {S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason));"
            );
            code.Close();
            var validatorField = validators.FirstOrDefault(v =>
                v.RequestType is not null
                && SymbolEqualityComparer.Default.Equals(v.RequestType, op.Operation.Request)
            );
            if (validatorField is not null)
            {
                code.Open($"else if ({validatorField.Name} is not null)");
                code.Line(
                    $"var validationErrors = await {validatorField.Name}.ValidateAsync(request, operation.InputCancellationToken).ConfigureAwait(false);"
                );
                code.Open("if (validationErrors is { Count: > 0 })");
                code.Line(
                    $"otDeferredProblem = {S}.ProblemCodes.Create(422, \"validation\", errors: validationErrors);"
                );
                code.Close();
                code.Close();
            }

            code.Open("if (otDeferredProblem is null)");
        }

        WriteCallContext(code);
        code.Open("if (_hubOperationHooks is not null && operation.TryRetain(0))");
        code.Line(
            "otDeferredHookException = await RunHubOperationHooksDeferredAsync(callContext, operation, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("if (otDeferredHookException is null && operation.TryRetain(0))");
        code.Line(
            $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (!operation.ServerEnded)");
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line("var otWriteReason = Write(operation.Codec, payload, response);");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line($"otDeferredException = new {S}.WireEncodeException(otWriteReason);");
        code.Close();
        code.Open("else");
        code.Line("otResponsePayload = payload.WrittenMemory;");
        code.Line("otHasResponse = true;");
        code.Close();
        code.Close();
        code.Close();
        if (expect)
        {
            code.Close();
        }

        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line("otDeferredException = ex;");
        code.Close();
        code.Close();
        code.Open("finally");
        code.Line($"{unaryGateField}.Release();");
        code.Close();
        code.Open("if (otDeferredHookException is not null)");
        code.Open("try");
        code.Line(
            "await operation.WriteHubOperationHookFailureAsync(otDeferredHookException, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        StubFaults(code);
        code.Close();
        if (expect)
        {
            code.Open("else if (otDeferredProblem is not null)");
            code.Open("try");
            code.Line(
                "await operation.WriteProblemAsync(otDeferredProblem, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            StubFaults(code);
            code.Close();
        }

        code.Open("else if (otDeferredException is not null)");
        code.Open("try");
        code.Line(
            "await operation.WriteUnhandledExceptionAsync(otDeferredException, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        StubFaults(code);
        code.Close();
        code.Open("else if (otHasResponse)");
        code.Open("try");
        code.Line(
            "await operation.WriteMessageAsync(otResponsePayload, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        StubFaults(code);
        code.Close();
    }

    private static void FileDownloadHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var expect = op.Operation.Request is not null;
        code.Line(
            $"var requestBytes = await DrainUnaryAsync(operation, {(expect ? "true" : "false")}, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        if (expect)
        {
            DecodeRequest(code, op.Operation.Request!);
            ValidateValue(
                code,
                "request",
                op.Operation.Request!,
                validators,
                "cancellationToken",
                "return;"
            );
        }

        WriteCallContext(code);
        EmitInvokeHubOperationHooks(code);
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var fileResult = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        // WriteDownloadAsync releases the chunk source of a call that ended while the handler ran.
        code.Line(
            $"await {S}.SessionFileStream.WriteDownloadAsync(operation, fileResult, operation.FileMessageLimitBytes, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        StubFaults(code);
    }

    private static void FileUploadHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        WriteSessionFileUploadIncoming(code, op);
        if (op.Operation.Request is not null)
        {
            ValidateValue(
                code,
                "request",
                op.Operation.Request!,
                validators,
                "cancellationToken",
                "return;"
            );
        }

        WriteCallContext(code);
        EmitInvokeHubOperationHooks(code);
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (incomingFault || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Open("if (!sawEnd)");
        code.Open(
            $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Parts(cancellationToken), false))"
        );
        code.Close();
        code.Open("if (incomingFault || !sawEnd || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code, hasIncomingFault: true);
        code.Open("finally");
        EmitObservePendingRead(code);
        code.Close();
    }

    private static void WriteSessionFileUploadIncoming(CodeWriter code, SessionOp op)
    {
        var expect = op.Operation.Request is not null;
        if (expect)
        {
            code.Line($"{TypeName(op.Operation.Request!)} request = default!;");
            code.Open("while (true)");
            code.Line(
                "var requestRaw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);"
            );
            code.Open("if (requestRaw.Length == 0)");
            code.Open("if (operation.Stream.PeerReset is not null)");
            code.Line("return;");
            code.Close();
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line(
                $"var requestFrameReason = {S}.FrameCodec.TryRead(requestRaw.Span, operation.Transport, operation.FileMessageLimitBytes, out var requestFrame, out var requestConsumed);"
            );
            code.Open($"if (requestFrameReason == {S}.FrameReason.FrameTooLarge)");
            code.Open(
                $"if (requestRaw.Span[0] is (byte){S}.FrameType.Message or (byte){S}.FrameType.Data)"
            );
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Open("else");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Line("return;");
            code.Close();
            code.Open("if (operation.Stream.PeerReset is not null && requestFrame is null)");
            code.Line("return;");
            code.Close();
            code.Open(
                $"if (requestFrameReason != {S}.FrameReason.None || requestFrame is null || requestConsumed != requestRaw.Length)"
            );
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Open($"if (requestFrame.Type == {S}.FrameType.End)");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Open($"if (requestFrame.Type == {S}.FrameType.Data)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {S}.ProblemCodes.FileDetail.DataBeforeHead), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Open($"if (requestFrame.Type != {S}.FrameType.Message)");
            code.Line(
                $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line(
                "var requestReason = Read(operation.Codec, requestFrame.Payload.Span, out request);"
            );
            code.Open($"if (requestReason != {Ser}.WireReason.None)");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
            );
            code.Line("return;");
            code.Close();
            code.Line("break;");
            code.Close();
        }

        code.Line(
            $"var judge = new {S}.FileTransferJudge(operation.Operation.File!, isDownload: false);"
        );
        code.Line("var incomingFault = false;");
        code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
        code.Line("var sawEnd = false;");
        code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{S}.FilePart> Parts({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("if (incomingFault)");
        ThrowIncomingAbort(code);
        code.Close();
        code.Open("if (sawEnd)");
        code.Line("yield break;");
        code.Close();
        code.Open("while (true)");
        code.Open("if (ct != cancellationToken && !cancellationToken.IsCancellationRequested)");
        code.Line("ct.ThrowIfCancellationRequested();");
        code.Close();
        code.Line("pendingRead ??= operation.Stream.ReadAsync(cancellationToken).AsTask();");
        code.Line(
            "var incoming = await (ct.CanBeCanceled && ct != cancellationToken && !cancellationToken.IsCancellationRequested ? pendingRead.WaitAsync(ct) : pendingRead).ConfigureAwait(false);"
        );
        code.Line("pendingRead = null;");
        code.Open("if (incoming.Length == 0)");
        code.Line("incomingFault = true;");
        code.Open("if (operation.Stream.PeerReset is null)");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        ThrowIncomingAbort(code);
        code.Close();
        code.Line(
            $"var frameReason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, operation.FileMessageLimitBytes, out var frame, out var consumed);"
        );
        code.Open($"if (frameReason == {S}.FrameReason.FrameTooLarge)");
        code.Line("incomingFault = true;");
        // OT-SES-340: a client MESSAGE or DATA refused from its length header is answered with PROBLEM 413.
        code.Open(
            $"if (incoming.Span[0] == (byte){S}.FrameType.Message || incoming.Span[0] == (byte){S}.FrameType.Data)"
        );
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        ThrowIncomingAbort(code);
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("incomingFault = true;");
        ThrowIncomingAbort(code);
        code.Close();
        code.Open(
            $"if (frameReason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
        );
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Open("if (judge.OnEnd() is { } endFault)");
        code.Line("incomingFault = true;");
        code.Line(
            "await operation.WriteProblemAsync(endFault, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Line("sawEnd = true;");
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type != {S}.FrameType.Message && frame.Type != {S}.FrameType.Data)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        // A DATA payload is the next bytes of the file as they are (OT-SES-114). A MESSAGE is only a head (OT-SES-323).
        code.Line($"{S}.FilePart part;");
        code.Open($"if (frame.Type == {S}.FrameType.Data)");
        code.Line($"part = new {S}.FilePart.Chunk(frame.Payload);");
        code.Close();
        code.Open("else");
        code.Line(
            $"var partReason = {S}.ProtocolCodec.ReadFilePart(operation.Codec, frame.Payload.Span, out var decoded);"
        );
        code.Open($"if (partReason != {Ser}.WireReason.None || decoded is not {S}.FilePart.Head)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(partReason == {Ser}.WireReason.None ? {Ser}.WireReason.WrongType : partReason)), cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Line("part = decoded;");
        code.Close();
        code.Open("if (judge.OnPart(part) is { } partFault)");
        code.Line("incomingFault = true;");
        code.Line(
            "await operation.WriteProblemAsync(partFault, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Line("yield return part;");
        code.Close();
        code.Close();
        WriteUploadFiles(code, op);
    }

    // The handler's files: a collection is the sequence of files; one TransferFile is the first file. The single file's
    // enumerator lives until the dispatch scope ends, so the handler can read the file to the end of the call.
    private static void WriteUploadFiles(CodeWriter code, SessionOp op)
    {
        if (!TakesSingleFile(op))
        {
            code.Line(
                $"var files = {S}.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken);"
            );
            return;
        }

        code.Line(
            $"await using var uploads = {S}.SessionFileStream.OpenUpload(Parts(cancellationToken), cancellationToken).GetAsyncEnumerator(cancellationToken);"
        );
        // The judge refuses an upload without its one file before the handler is called (OT-SES-325).
        code.Open("if (!await uploads.MoveNextAsync().ConfigureAwait(false))");
        code.Line(
            "throw new global::System.InvalidOperationException(\"The file upload carried no file.\");"
        );
        code.Close();
        code.Line("var file = uploads.Current;");
    }

    // The catalog's maxFiles decides: 1 (or absent) is one TransferFile parameter; more is IAsyncEnumerable<TransferFile>.
    // ServerCatalogGenerator refuses a handler whose parameter does not match, so the parameter agrees with this choice.
    private static bool TakesSingleFile(SessionOp op) => op.Operation.File?.MaxFiles == 1;

    // OT-SES-814: raw REST upload iff file-upload has no request and maxFiles is 1.
    private static bool IsRawFileUpload(SessionOp op) =>
        op.Operation.Shape == "file-upload" && op.Operation.Request is null && TakesSingleFile(op);

    private static void EmitInvokeHubOperationHooks(CodeWriter code)
    {
        code.Open("if (_hubOperationHooks is not null)");
        ReturnIfInputWithheld(code);
        code.Open(
            "if (!await RunHubOperationHooksAsync(callContext, operation, cancellationToken).ConfigureAwait(false))"
        );
        code.Line("return;");
        code.Close();
        code.Close();
    }

    private static void EmitRunHubOperationHooks(CodeWriter code, bool includeDeferred)
    {
        code.Open(
            $"private async {Tasks}.ValueTask<bool> RunHubOperationHooksAsync({S}.CallContext callContext, {S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        code.Open("try");
        code.Line("var otHooks = _hubOperationHooks!;");
        code.Open("for (var otIndex = 0; otIndex < otHooks.Count; otIndex++)");
        code.Line(
            "await otHooks[otIndex].BeforeOperationAsync(_hubServices!, callContext, operation.Operation, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("return true;");
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line(
            "await operation.WriteHubOperationHookFailureAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return false;");
        code.Close();
        code.Close();
        if (!includeDeferred)
        {
            return;
        }

        code.Open(
            $"private async {Tasks}.ValueTask<{Sys}.Exception?> RunHubOperationHooksDeferredAsync({S}.CallContext callContext, {S}.OperationCall operation, {Threading}.CancellationToken cancellationToken)"
        );
        code.Open("try");
        code.Line("var otHooks = _hubOperationHooks!;");
        code.Open("for (var otIndex = 0; otIndex < otHooks.Count; otIndex++)");
        code.Line(
            "await otHooks[otIndex].BeforeOperationAsync(_hubServices!, callContext, operation.Operation, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("return null;");
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line("return ex;");
        code.Close();
        code.Close();
    }

    // OT-SES-266: looked at immediately before every handler call. What made the input go (a revocation, the end of
    // the hold) can come after it was read, while it was decoded or validated.
    private static void ReturnIfInputWithheld(CodeWriter code)
    {
        code.Open("if (!operation.TryRetain(0))");
        code.Line("return;");
        code.Close();
    }

    private static void ServerStreamHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        code.Line(
            "var requestBytes = await DrainUnaryAsync(operation, true, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (requestBytes is null)");
        code.Line("return;");
        code.Close();
        DecodeRequest(code, op.Operation.Request!);
        ValidateValue(
            code,
            "request",
            op.Operation.Request!,
            validators,
            "cancellationToken",
            "return;"
        );
        WriteCallContext(code);
        EmitInvokeHubOperationHooks(code);
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Open(
            $"await foreach (var item in {AsyncEnum}.ConfigureAwait({stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}), false))"
        );
        WriteItem(code, "item");
        code.Close();
        code.Open("if (!operation.ServerEnded)");
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        StubFaults(code);
    }

    private static void ClientStreamHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var requestType = TypeName(op.Operation.Request!);
        var validatorField = validators.FirstOrDefault(v =>
            v.RequestType is not null
            && SymbolEqualityComparer.Default.Equals(v.RequestType, op.Operation.Request)
        );
        code.Line("var incomingFault = false;");
        code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
        code.Line("var sawEnd = false;");
        code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
        EmitStreamIncoming(code, requestType, validatorField?.Name);
        WriteCallContext(code);
        EmitInvokeHubOperationHooks(code);
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Line(
            $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (incomingFault || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Open("if (!sawEnd)");
        code.Open(
            $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Incoming(cancellationToken), false))"
        );
        code.Close();
        code.Open("if (incomingFault || !sawEnd || operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code, hasIncomingFault: true);
        code.Open("finally");
        EmitObservePendingRead(code);
        code.Close();
    }

    private static void EmitObservePendingRead(CodeWriter code)
    {
        code.Open("if (pendingRead is not null)");
        code.Line(
            $"_ = pendingRead.ContinueWith(static t => _ = t.Exception, {Threading}.CancellationToken.None, {Tasks}.TaskContinuationOptions.OnlyOnFaulted | {Tasks}.TaskContinuationOptions.ExecuteSynchronously, {Tasks}.TaskScheduler.Default);"
        );
        code.Close();
    }

    private static void EmitStreamIncoming(
        CodeWriter code,
        string requestType,
        string? validatorExpr
    )
    {
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{requestType}> Incoming({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("if (incomingFault)");
        ThrowIncomingAbort(code);
        code.Close();
        code.Open("if (sawEnd)");
        code.Line("yield break;");
        code.Close();
        code.Open("while (true)");
        // The call's own token is judged by the stream: a session that ended still yields what had arrived (OT-SES-266).
        code.Open("if (ct != cancellationToken && !cancellationToken.IsCancellationRequested)");
        code.Line("ct.ThrowIfCancellationRequested();");
        code.Close();
        code.Line("pendingRead ??= operation.Stream.ReadAsync(cancellationToken).AsTask();");
        code.Line(
            "var incoming = await (ct.CanBeCanceled && ct != cancellationToken && !cancellationToken.IsCancellationRequested ? pendingRead.WaitAsync(ct) : pendingRead).ConfigureAwait(false);"
        );
        code.Line("pendingRead = null;");
        code.Open("if (incoming.Length == 0)");
        code.Line("incomingFault = true;");
        code.Open("if (operation.Stream.PeerReset is null)");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        ThrowIncomingAbort(code);
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
        code.Line("incomingFault = true;");
        code.Open($"if (incoming.Span[0] == (byte){S}.FrameType.Message)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        ThrowIncomingAbort(code);
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("incomingFault = true;");
        ThrowIncomingAbort(code);
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
        );
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Line("sawEnd = true;");
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type != {S}.FrameType.Message)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        code.Line(
            "var heldCharge = (int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span));"
        );
        code.Line($"{requestType} item;");
        code.Line($"{Ser}.WireReason itemReason;");
        code.Open("try");
        code.Line("itemReason = Read(operation.Codec, frame.Payload.Span, out item);");
        code.Close();
        code.Open("finally");
        code.Line("operation.ReleaseRetained(heldCharge);");
        code.Close();
        code.Open($"if (itemReason != {Ser}.WireReason.None)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(itemReason)), cancellationToken).ConfigureAwait(false);"
        );
        ThrowIncomingAbort(code);
        code.Close();
        if (validatorExpr is not null)
        {
            code.Open($"if ({validatorExpr} is not null)");
            code.Line($"{Coll}.IReadOnlyList<{S}.ProblemError>? otValidationErrors;");
            code.Open("try");
            code.Line(
                $"otValidationErrors = await {validatorExpr}.ValidateAsync(item, operation.InputCancellationToken).ConfigureAwait(false);"
            );
            code.Close();
            code.Open(
                $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
            );
            code.Line("throw;");
            code.Close();
            code.Open($"catch ({S}.ProblemException ex)");
            code.Line("incomingFault = true;");
            code.Line(
                "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
            );
            ThrowIncomingAbort(code);
            code.Close();
            code.Open($"catch ({Sys}.Exception ex)");
            code.Line("incomingFault = true;");
            code.Line(
                "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
            );
            ThrowIncomingAbort(code);
            code.Close();
            code.Open("if (otValidationErrors is { Count: > 0 })");
            code.Line("incomingFault = true;");
            code.Line(
                $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: otValidationErrors), cancellationToken).ConfigureAwait(false);"
            );
            ThrowIncomingAbort(code);
            code.Close();
            code.Close();
        }

        // The session may have stopped giving input while the item was validated.
        code.Open("if (!operation.TryRetain(0))");
        code.Line("incomingFault = true;");
        ThrowIncomingAbort(code);
        code.Close();
        code.Line("yield return item;");
        code.Close();
        code.Close();
    }

    private static void ThrowIncomingAbort(CodeWriter code)
    {
        code.Line($"incomingAbort ??= new {Sys}.OperationCanceledException();");
        code.Line("throw incomingAbort;");
    }

    private static void DuplexHandle(
        CodeWriter code,
        SessionOp op,
        string stub,
        IMethodSymbol method,
        IReadOnlyList<HandlerField> validators,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var requestType = TypeName(op.Operation.Request!);
        var validatorField = validators.FirstOrDefault(v =>
            v.RequestType is not null
            && SymbolEqualityComparer.Default.Equals(v.RequestType, op.Operation.Request)
        );
        code.Line("var incomingFault = false;");
        code.Line($"{Sys}.OperationCanceledException? incomingAbort = null;");
        code.Line("var sawEnd = false;");
        code.Line($"{Tasks}.Task<{Sys}.ReadOnlyMemory<byte>>? pendingRead = null;");
        EmitStreamIncoming(code, requestType, validatorField?.Name);
        WriteCallContext(code);
        EmitInvokeHubOperationHooks(code);
        code.Open("try");
        ReturnIfInputWithheld(code);
        code.Open(
            $"await foreach (var item in {AsyncEnum}.ConfigureAwait({stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}), false))"
        );
        WriteItem(code, "item");
        code.Close();
        code.Open("if (!incomingFault && !operation.ServerEnded)");
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        StubFaults(code, hasIncomingFault: true);
        code.Open("finally");
        EmitObservePendingRead(code);
        code.Close();
    }

    private static void DecodeRequest(CodeWriter code, ITypeSymbol request)
    {
        code.Line($"{TypeName(request)} request;");
        code.Line("var requestReason = Read(operation.Codec, requestBytes, out request);");
        code.Line(
            "operation.ReleaseRetained((int)(requestBytes.Length + 64 * CountValues(operation.Codec, requestBytes)));"
        );
        code.Open($"if (requestReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
    }

    private static void ValidateValue(
        CodeWriter code,
        string expr,
        ITypeSymbol request,
        IReadOnlyList<HandlerField> validators,
        string cancellation,
        params string[] onFail
    )
    {
        var field = validators.FirstOrDefault(v =>
            v.RequestType is not null
            && SymbolEqualityComparer.Default.Equals(v.RequestType, request)
        );
        if (field is null)
        {
            return;
        }

        code.Open($"if ({field.Name} is not null)");
        code.Line(
            $"var validationErrors = await {field.Name}.ValidateAsync({expr}, operation.InputCancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (validationErrors is { Count: > 0 })");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: validationErrors), {cancellation}).ConfigureAwait(false);"
        );
        foreach (var line in onFail)
        {
            code.Line(line);
        }

        code.Close();
        code.Close();
    }

    private static void WriteCallContext(CodeWriter code)
    {
        code.Line(
            $"var callContext = new {S}.CallContext(operation.Operation.Key, operation.Principal, {S}.CallContext.FromSession(operation.Transport), operation.Codec, operation.RemoteAddress);"
        );
    }

    private static string InvokeArgs(
        SessionOp op,
        IMethodSymbol method,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var args = new List<string>();
        var pathIndex = 0;
        foreach (var parameter in method.Parameters)
        {
            if (
                cancellationToken is not null
                && SymbolEqualityComparer.Default.Equals(parameter.Type, cancellationToken)
            )
            {
                args.Add("cancellationToken");
                continue;
            }

            if (
                callContext is not null
                && SymbolEqualityComparer.Default.Equals(parameter.Type, callContext)
            )
            {
                args.Add("callContext");
                continue;
            }

            if (
                pathIndex < op.Operation.Parameters.Count
                && string.Equals(
                    parameter.Name,
                    op.Operation.Parameters[pathIndex].Name,
                    StringComparison.Ordinal
                )
            )
            {
                args.Add(Ident(op.Operation.Parameters[pathIndex].Name));
                pathIndex++;
                continue;
            }

            if (op.Operation.Shape is "client-stream" or "duplex")
            {
                args.Add("Incoming(cancellationToken)");
                continue;
            }

            if (op.Operation.Shape == "file-upload" && IsTransferFile(parameter.Type))
            {
                args.Add("file");
                continue;
            }

            if (
                op.Operation.Shape == "file-upload"
                && IsAsyncEnumerableOfTransferFile(parameter.Type)
            )
            {
                args.Add("files");
                continue;
            }

            args.Add("request");
        }

        return string.Join(", ", args);
    }

    private static bool IsTransferFile(ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString()
        == ServerCatalogGenerator.TRANSFER_FILE;

    // A list pattern would need System.Index, which the netstandard2.0 generator does not have.
    private static bool IsAsyncEnumerableOfTransferFile(ITypeSymbol type) =>
        type
            is INamedTypeSymbol
            {
                IsGenericType: true,
                Name: "IAsyncEnumerable",
                TypeArguments: { Length: 1 } arguments,
            }
        && IsTransferFile(arguments[0]);

    private static void StubFaults(CodeWriter code, bool hasIncomingFault = false)
    {
        code.Open($"catch ({S}.ProblemException ex)");
        code.Line(
            "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        if (hasIncomingFault)
        {
            code.Open(
                $"catch ({Sys}.OperationCanceledException ex) when (ReferenceEquals(ex, incomingAbort))"
            );
            code.Line("return;");
            code.Close();
        }

        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested || operation.InputCancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line(
            "await operation.WriteUnhandledExceptionAsync(ex, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
    }

    private static void WriteResponse(CodeWriter code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var otWriteReason = Write(operation.Codec, payload, {name});");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteUnhandledExceptionAsync(new {S}.WireEncodeException(otWriteReason), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        code.Line(
            "await operation.WriteMessageAsync(payload.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
    }

    private static void WriteItem(CodeWriter code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var otWriteReason = Write(operation.Codec, payload, {name});");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteUnhandledExceptionAsync(new {S}.WireEncodeException(otWriteReason), cancellationToken).ConfigureAwait(false);"
        );
        code.Line("return;");
        code.Close();
        code.Line(
            "await operation.WriteMessageAsync(payload.WrittenMemory, cancellationToken).ConfigureAwait(false);"
        );
    }

    private sealed class HandlerField(
        string type,
        string name,
        string param,
        ITypeSymbol? requestType = null
    )
    {
        internal string Type { get; } = type;

        internal string Name { get; } = name;

        internal string Param { get; } = param;

        internal ITypeSymbol? RequestType { get; } = requestType;

        internal static HandlerField Of(INamedTypeSymbol type, string param)
        {
            var ident = Ident(param);
            return new HandlerField(TypeName(type), "_" + ident.TrimStart('@'), ident);
        }
    }
}
