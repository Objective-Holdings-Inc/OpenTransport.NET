using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

internal static partial class ServerDispatchEmitter
{
    private static string DispatcherText(
        CatalogServiceInput service,
        string catalogName,
        string dispatcherName,
        string access,
        IReadOnlyList<SessionOp> dispatchable,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var code = new CodeWriter();
        var fields = new List<HandlerField>();
        if (dispatchable.Any(o => o.Hub is null) && service.Symbol is INamedTypeSymbol serviceType)
        {
            fields.Add(HandlerField.Of(serviceType, "service"));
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
        var seenValidators = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var op in dispatchable.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            if (op.Operation.Request is null || !seenValidators.Add(op.Operation.Request))
            {
                continue;
            }

            var typeName = $"{S}.IRequestValidator<{TypeName(op.Operation.Request)}>";
            var param = Ident(Camel(op.Operation.Request.Name) + "Validator");
            validators.Add(
                new HandlerField(
                    typeName + "?",
                    "_" + param.TrimStart('@'),
                    param,
                    op.Operation.Request
                )
            );
        }

        code.Line(
            "/// <summary>Dispatches accepted calls to the authored handlers. No reflection.</summary>"
        );
        code.Open($"{access} sealed class {dispatcherName} : {S}.IOperationHandler");
        foreach (var field in fields)
        {
            code.Line($"private readonly {field.Type} {field.Name};");
        }

        foreach (var field in validators)
        {
            code.Line($"private readonly {field.Type} {field.Name};");
        }

        var ctorParams = string.Join(
            ", ",
            fields
                .Select(f => $"{f.Type} {f.Param}")
                .Concat(validators.Select(f => $"{f.Type} {f.Param} = null"))
        );
        code.Line("/// <summary>Binds the authored handlers this dispatcher calls.</summary>");
        code.Open($"public {dispatcherName}({ctorParams})");
        foreach (var field in fields)
        {
            code.Line($"{Sys}.ArgumentNullException.ThrowIfNull({field.Param});");
            code.Line($"{field.Name} = {field.Param};");
        }

        foreach (var field in validators)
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
            HandleMethod(code, op, fields, validators, callContext, cancellationToken);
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
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var stub = op.Hub is null
            ? fields
                .First(f => op.Service.Symbol is INamedTypeSymbol s && f.Type == TypeName(s))
                .Name
            : fields.First(f => op.Hub.Symbol is INamedTypeSymbol h && f.Type == TypeName(h)).Name;
        var method = (IMethodSymbol)op.Operation.Symbol!;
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
            $"var callContext = new {S}.CallContext(operation.Operation.Key, operation.Principal, {S}.CallContext.FromSession(operation.Transport), operation.Codec);"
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
