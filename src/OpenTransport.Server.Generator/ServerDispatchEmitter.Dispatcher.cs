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

        foreach (var hub in service.Hubs.OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (dispatchable.All(o => o.Hub != hub) || hub.Symbol is not INamedTypeSymbol hubType)
            {
                continue;
            }

            fields.Add(HandlerField.Of(hubType, Ident(Camel(hubType.Name))));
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

        var ctorParams = string.Join(
            ", ",
            fields
                .Select(f => $"{f.Type} {f.Param}")
                .Concat(optionalFields.Select(f => $"{f.Type} {f.Param} = null"))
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
            HandleMethod(
                code,
                op,
                fields,
                validators,
                singleValidatorFactories,
                callContext,
                cancellationToken,
                useDiScopeFactory
            );
        }

        if (useFactoryFallback)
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

        FrameHelpers(code, dispatchable.Any(o => o.Operation.Shape == "client-stream"));
        WireHelpers(code, TypesOf(dispatchable));
        code.Close();
        return code.ToString();
    }

    private static void HandleMethod(
        CodeWriter code,
        SessionOp op,
        IReadOnlyList<HandlerField> fields,
        IReadOnlyList<HandlerField> validators,
        IReadOnlyList<HandlerField> singleValidatorFactories,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        bool useDiScopeFactory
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

        var stub = fields
            .First(f => op.Hub.Symbol is INamedTypeSymbol h && f.Type == TypeName(h))
            .Name;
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
                UnaryHandle(code, op, stub, method, validators, callContext, cancellationToken);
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
                WriteCallContext(code);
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
                WriteCallContext(code);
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
                code.Line($"var messages = new {Coll}.List<{requestType}>();");
                code.Open(
                    $"if (!await DrainMessagesAsync<{requestType}>(operation, messages, Read, cancellationToken).ConfigureAwait(false))"
                );
                code.Line("return;");
                code.Close();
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

                if (useDiScopeFactory || validatorFactory is not null)
                {
                    code.Open("if (otValidator is not null)");
                    code.Open("foreach (var item in messages)");
                    code.Line(
                        "var otValidationErrors = await otValidator.ValidateAsync(item, cancellationToken).ConfigureAwait(false);"
                    );
                    code.Open("if (otValidationErrors is { Count: > 0 })");
                    code.Line(
                        $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: otValidationErrors), cancellationToken).ConfigureAwait(false);"
                    );
                    code.Line("return;");
                    code.Close();
                    code.Close();
                    code.Close();
                }

                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                WriteCallContext(code);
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
            case "duplex":
            {
                var requestType = TypeName(op.Operation.Request!);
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

                code.Line("var incomingFault = false;");
                code.Open(
                    $"async {Coll}.IAsyncEnumerable<{requestType}> Incoming({CancelAttr} {Threading}.CancellationToken ct)"
                );
                code.Open("while (true)");
                code.Line(
                    "var incoming = await operation.Stream.ReadAsync(ct).ConfigureAwait(false);"
                );
                code.Open("if (incoming.Length == 0)");
                code.Open("if (operation.Stream.PeerReset is not null)");
                code.Line("yield break;");
                code.Close();
                code.Line("incomingFault = true;");
                code.Line(
                    $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
                );
                code.Line("yield break;");
                code.Close();
                code.Line(
                    $"var reason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
                );
                code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
                code.Line("incomingFault = true;");
                code.Open($"if (incoming.Span[0] == (byte){S}.FrameType.Message)");
                code.Line(
                    $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, ct).ConfigureAwait(false);"
                );
                code.Close();
                code.Open("else");
                code.Line(
                    $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, ct).ConfigureAwait(false);"
                );
                code.Close();
                code.Line("yield break;");
                code.Close();
                code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
                code.Line("yield break;");
                code.Close();
                code.Open(
                    $"if (reason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
                );
                code.Line("incomingFault = true;");
                code.Line(
                    $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
                );
                code.Line("yield break;");
                code.Close();
                code.Open($"if (frame.Type == {S}.FrameType.End)");
                code.Line("yield break;");
                code.Close();
                code.Open($"if (frame.Type != {S}.FrameType.Message)");
                code.Line("incomingFault = true;");
                code.Line(
                    $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
                );
                code.Line("yield break;");
                code.Close();
                code.Line($"{requestType} item;");
                code.Line("var itemReason = Read(operation.Codec, frame.Payload.Span, out item);");
                code.Line(
                    "operation.ReleaseRetained((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span)));"
                );
                code.Open($"if (itemReason != {Ser}.WireReason.None)");
                code.Line("incomingFault = true;");
                code.Line(
                    $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(itemReason)), ct).ConfigureAwait(false);"
                );
                code.Line("yield break;");
                code.Close();
                if (useDiScopeFactory || validatorFactory is not null)
                {
                    code.Open("if (otValidator is not null)");
                    code.Line(
                        "var otValidationErrors = await otValidator.ValidateAsync(item, ct).ConfigureAwait(false);"
                    );
                    code.Open("if (otValidationErrors is { Count: > 0 })");
                    code.Line(
                        $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(422, \"validation\", errors: otValidationErrors), ct).ConfigureAwait(false);"
                    );
                    code.Line("incomingFault = true;");
                    code.Line("yield break;");
                    code.Close();
                    code.Close();
                }

                code.Line("yield return item;");
                code.Close();
                code.Close();
                ResolveSingleEndpoint(code, useDiScopeFactory, endpointType, factoryField);
                WriteCallContext(code);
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
                CloseSingleScope(code, useDiScopeFactory, validatorFactory is not null);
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
        bool hasNonDiValidator
    )
    {
        code.Close();
        StubFaults(code);
        if (useDiScopeFactory)
        {
            code.Close();
            code.Open("finally");
            code.Line("await otScope.DisposeAsync().ConfigureAwait(false);");
            code.Close();
            return;
        }

        code.Open("finally");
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
            $"var otValidationErrors = await otValidator.ValidateAsync({expr}, {cancellation}).ConfigureAwait(false);"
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
            $"var otValidationErrors = await otValidator.ValidateAsync({expr}, {cancellation}).ConfigureAwait(false);"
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

    private static void UnaryHandle(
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
        code.Open("try");
        code.Line(
            $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code);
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
        code.Open("try");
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
        code.Line($"var messages = new {Coll}.List<{requestType}>();");
        code.Open(
            $"if (!await DrainMessagesAsync<{requestType}>(operation, messages, Read, cancellationToken).ConfigureAwait(false))"
        );
        code.Line("return;");
        code.Close();
        code.Open("foreach (var item in messages)");
        ValidateValue(
            code,
            "item",
            op.Operation.Request!,
            validators,
            "cancellationToken",
            "return;"
        );
        code.Close();
        WriteCallContext(code);
        code.Open("try");
        code.Line(
            $"var response = await {stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (operation.ServerEnded)");
        code.Line("return;");
        code.Close();
        WriteResponse(code, "response");
        code.Close();
        StubFaults(code);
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
        code.Line("var incomingFault = false;");
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{requestType}> Incoming({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("while (true)");
        code.Line("var incoming = await operation.Stream.ReadAsync(ct).ConfigureAwait(false);");
        code.Open("if (incoming.Length == 0)");
        code.Open($"if (operation.Stream.PeerReset is not null)");
        code.Line("yield break;");
        code.Close();
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Line(
            $"var reason = {S}.FrameCodec.TryRead(incoming.Span, operation.Transport, {S}.SessionLimits.MessagePayload, out var frame, out var consumed);"
        );
        code.Open($"if (reason == {S}.FrameReason.FrameTooLarge)");
        code.Line("incomingFault = true;");
        code.Open($"if (incoming.Span[0] == (byte){S}.FrameType.Message)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.PayloadTooLarge, ct).ConfigureAwait(false);"
        );
        code.Close();
        code.Open("else");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.TooLarge, ct).ConfigureAwait(false);"
        );
        code.Close();
        code.Line("yield break;");
        code.Close();
        code.Open("if (operation.Stream.PeerReset is not null && frame is null)");
        code.Line("yield break;");
        code.Close();
        code.Open(
            $"if (reason != {S}.FrameReason.None || frame is null || consumed != incoming.Length)"
        );
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type == {S}.FrameType.End)");
        code.Line("yield break;");
        code.Close();
        code.Open($"if (frame.Type != {S}.FrameType.Message)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.Stream.ResetAsync({S}.StreamResetCode.FrameError, ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        code.Line($"{requestType} item;");
        code.Line("var itemReason = Read(operation.Codec, frame.Payload.Span, out item);");
        code.Line(
            "operation.ReleaseRetained((int)(frame.Payload.Length + 64 * CountValues(operation.Codec, frame.Payload.Span)));"
        );
        code.Open($"if (itemReason != {Ser}.WireReason.None)");
        code.Line("incomingFault = true;");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(itemReason)), ct).ConfigureAwait(false);"
        );
        code.Line("yield break;");
        code.Close();
        ValidateValue(
            code,
            "item",
            op.Operation.Request!,
            validators,
            "ct",
            "incomingFault = true;",
            "yield break;"
        );
        code.Line("yield return item;");
        code.Close();
        code.Close();
        WriteCallContext(code);
        code.Open("try");
        code.Open(
            $"await foreach (var item in {AsyncEnum}.ConfigureAwait({stub}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}), false))"
        );
        WriteItem(code, "item");
        code.Close();
        code.Open("if (!incomingFault && !operation.ServerEnded)");
        code.Line("await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);");
        code.Close();
        code.Close();
        StubFaults(code);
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
            $"var validationErrors = await {field.Name}.ValidateAsync({expr}, {cancellation}).ConfigureAwait(false);"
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
                args.Add(
                    op.Operation.Shape == "duplex"
                        ? "Incoming(cancellationToken)"
                        : "Enumerate(messages)"
                );
                continue;
            }

            args.Add("request");
        }

        return string.Join(", ", args);
    }

    private static void StubFaults(CodeWriter code)
    {
        code.Open($"catch ({S}.ProblemException ex)");
        code.Line(
            "await WriteApplicationProblemAsync(operation, ex.Problem, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open($"catch ({Sys}.OperationCanceledException)");
        code.Line("throw;");
        code.Close();
        code.Open("catch");
        code.Line("await WriteUnhandledAsync(operation, cancellationToken).ConfigureAwait(false);");
        code.Close();
    }

    private static void WriteResponse(CodeWriter code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Open($"if (Write(operation.Codec, payload, {name}) != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.InternalError, cancellationToken).ConfigureAwait(false);"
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
        code.Open($"if (Write(operation.Codec, payload, {name}) != {Ser}.WireReason.None)");
        code.Line(
            $"await operation.WriteProblemAsync({S}.ProblemCodes.InternalError, cancellationToken).ConfigureAwait(false);"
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
