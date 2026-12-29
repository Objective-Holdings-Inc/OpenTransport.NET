using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using OpenTransport.Serialization.Generator;

namespace OpenTransport.Server.Generator;

internal static partial class ServerDispatchEmitter
{
    private const string RestNs = "global::OpenTransport.Session.Rest";
    private const string Di = "global::Microsoft.Extensions.DependencyInjection";
    private const string RestRegistration =
        RestNs + ".RestServiceCollectionExtensions.AddOpenTransportRest(services);";

    private static string RestText(
        CatalogServiceInput service,
        string serviceName,
        string access,
        IReadOnlyList<SessionOp> restOps,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken,
        bool includeAdd,
        bool registersCors
    )
    {
        var code = new CodeWriter();
        var restPaths = new HashSet<string>(
            restOps.Select(o => o.ComposedPath),
            StringComparer.Ordinal
        );
        var notAllowed = RestNotAllowedPaths(service, restPaths);
        code.Line(
            "/// <summary>Maps the REST projection of this service (OT-SES-800 to OT-SES-840).</summary>"
        );
        code.Open($"{access} static class {serviceName}Rest");
        if (includeAdd)
        {
            WriteRestAddHelper(code, service, serviceName, access, restOps, registersCors);
        }

        code.Line(
            "/// <summary>Maps REST operations, 405 routes for session-only and non-REST shapes, and an optional 404 fallback.</summary>"
        );
        code.Open(
            $"{access} static global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder Map{serviceName}Rest(this global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, {RestNs}.RestHost host, bool fallback = false)"
        );
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(endpoints);");
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(host);");
        if (registersCors)
        {
            code.Line(
                $"var boundCorsPolicyName = global::OpenTransport.Session.AspNetCore.OpenTransportCorsServiceCollectionExtensions.GetOpenTransportCorsPolicyName(endpoints.ServiceProvider, {Quote(service.Id)});"
            );
        }

        var corsArg = registersCors ? ", boundCorsPolicyName" : string.Empty;
        foreach (var op in restOps.OrderBy(o => o.ComposedPath, StringComparer.Ordinal))
        {
            code.Line(
                $"{RestNs}.RestEndpointRouteBuilderExtensions.MapOpenTransportRest(endpoints, new {RestNs}.RestOperation({Quote(op.Operation.Method!)}, {Quote(op.ComposedPath)}, {RestDescriptor(op)}, Invoke_{op.Constant}), host{corsArg});"
            );
        }

        foreach (var path in notAllowed)
        {
            code.Line(
                $"{RestNs}.RestEndpointRouteBuilderExtensions.MapOpenTransportNotAllowed(endpoints, {Quote(path)}, host{corsArg});"
            );
        }

        code.Open("if (fallback)");
        code.Line(
            $"{RestNs}.RestEndpointRouteBuilderExtensions.MapOpenTransportRestFallback(endpoints);"
        );
        code.Close();
        code.Line("return endpoints;");
        code.Close();
        foreach (var op in restOps.OrderBy(o => o.Constant, StringComparer.Ordinal))
        {
            WriteRestInvoker(code, op, callContext, cancellationToken);
        }

        WireHelpers(code, TypesOf(restOps), service.SharedNames);
        code.Close();
        return code.ToString();
    }

    private static void WriteRestAddHelper(
        CodeWriter code,
        CatalogServiceInput service,
        string serviceName,
        string access,
        IReadOnlyList<SessionOp> restOps,
        bool registersCors
    )
    {
        code.Line(
            "/// <summary>Registers the single endpoint classes and hub types this REST host resolves.</summary>"
        );
        var addSignature = registersCors
            ? $"{access} static {Di}.IServiceCollection Add{serviceName}(this {Di}.IServiceCollection services, string? corsPolicyName = null)"
            : $"{access} static {Di}.IServiceCollection Add{serviceName}(this {Di}.IServiceCollection services)";
        code.Open(addSignature);
        code.Line($"{Sys}.ArgumentNullException.ThrowIfNull(services);");
        var registered = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (
            var handlerType in restOps
                .Select(HandlerTypeOf)
                .OrderBy(TypeName, StringComparer.Ordinal)
        )
        {
            if (registered.Add(handlerType))
            {
                code.Line(
                    $"{Di}.ServiceCollectionServiceExtensions.AddScoped<{TypeName(handlerType)}>(services);"
                );
            }
        }

        if (registersCors)
        {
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

        code.Line(RestRegistration);
        code.Line("return services;");
        code.Close();
    }

    private static SortedSet<string> RestNotAllowedPaths(
        CatalogServiceInput service,
        HashSet<string> restPaths
    )
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var op in service.Operations)
        {
            var path = CatalogPath.Join(service.Pattern, op.Pattern);
            if (!restPaths.Contains(path))
            {
                paths.Add(path);
            }
        }

        foreach (var hub in service.Hubs)
        {
            foreach (var op in hub.Operations)
            {
                var path = CatalogPath.Join(service.Pattern, hub.Pattern, op.Pattern);
                if (!restPaths.Contains(path))
                {
                    paths.Add(path);
                }
            }

            // The catch-all reserves every path below the client channel too (OT-SES-800).
            paths.Add(
                CatalogPath.Join(service.Pattern, hub.Pattern, "client")
                    + "/{**opentransportClientChannel}"
            );
        }

        return paths;
    }

    private static string RestDescriptor(SessionOp op)
    {
        var shape = op.Operation.Shape switch
        {
            "unary" => "Unary",
            "server-stream" => "ServerStream",
            "client-stream" => "ClientStream",
            _ => "Unary",
        };
        var slots = string.Join(
            ", ",
            op.Operation.Parameters.Select(p =>
            {
                var info = RequireSlot(p.Type, false);
                return $"new {S}.ParameterSlot({Quote(p.Name)}, {S}.SlotKind.{info.Kind})";
            })
        );
        var roles = RolesLiteral(
            EffectiveRoles(op.Operation.Security, op.Hub?.Security, op.Service.Security)
        );
        var problems =
            op.Operation.Problems.Count == 0
                ? "[]"
                : "["
                    + string.Join(
                        ", ",
                        op.Operation.Problems.Select(p => p.ToString(CultureInfo.InvariantCulture))
                    )
                    + "]";
        return $"new {S}.OperationDescriptor({Quote(op.ComposedPath)}, {S}.CallShape.{shape}, [{slots}], {roles}, problems: {problems})";
    }

    private static void WriteRestInvoker(
        CodeWriter code,
        SessionOp op,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var method = (IMethodSymbol)op.Operation.Symbol!;
        var stubType = TypeName(HandlerTypeOf(op));
        code.Open(
            $"private static async {Tasks}.ValueTask Invoke_{op.Constant}({RestNs}.RestInvocation invocation, {Threading}.CancellationToken cancellationToken)"
        );
        for (var i = 0; i < op.Operation.Parameters.Count; i++)
        {
            var p = op.Operation.Parameters[i];
            var info = RequireSlot(p.Type, false);
            code.Line(
                $"var {Ident(p.Name)}Slot = invocation.Parameters[{i.ToString(CultureInfo.InvariantCulture)}];"
            );
            RestReadSlot(code, Ident(p.Name), info);
        }

        switch (op.Operation.Shape)
        {
            case "unary":
                RestUnary(code, op, stubType, method, callContext, cancellationToken);
                break;
            case "server-stream":
                RestServerStream(code, op, stubType, method, callContext, cancellationToken);
                break;
            case "client-stream":
                RestClientStream(code, op, stubType, method, callContext, cancellationToken);
                break;
        }

        code.Close();
    }

    private static void RestReadSlot(CodeWriter code, string name, SlotInfo info)
    {
        var pattern = $"{S}.SlotValue.{info.Kind}Value {name}Value";
        code.Open($"if ({name}Slot is not {pattern})");
        code.Line(
            $"invocation.CompleteProtocolProblem({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode({name}Slot is {S}.SlotValue.NullValue ? {Ser}.WireReason.NullNotAllowed : {Ser}.WireReason.WrongType)));"
        );
        code.Line("return;");
        code.Close();
        if (info.EnumName is { } enumName)
        {
            code.Line($"var {name} = ({enumName}){name}Value.Value;");
            return;
        }

        code.Line($"var {name} = {name}Value.Value;");
    }

    private static void RestUnary(
        CodeWriter code,
        SessionOp op,
        string stubType,
        IMethodSymbol method,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        if (op.Operation.Request is not null)
        {
            RestDecodeRequest(code, op.Operation.Request);
            RestValidate(code, "request", op.Operation.Request);
        }

        code.Line(
            $"var stub = {Di}.ServiceProviderServiceExtensions.GetRequiredService<{stubType}>(invocation.RequestServices);"
        );
        code.Line($"var callContext = invocation.Context;");
        var callReceiver = InvokeReceiver("stub", method, op.Hub?.Symbol as INamedTypeSymbol);
        code.Line(
            $"var response = await {callReceiver}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        RestCompleteUnary(code, "response");
    }

    private static void RestServerStream(
        CodeWriter code,
        SessionOp op,
        string stubType,
        IMethodSymbol method,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        if (op.Operation.Request is not null)
        {
            RestDecodeRequest(code, op.Operation.Request);
            RestValidate(code, "request", op.Operation.Request);
        }

        code.Line(
            $"var stub = {Di}.ServiceProviderServiceExtensions.GetRequiredService<{stubType}>(invocation.RequestServices);"
        );
        code.Line("var callContext = invocation.Context;");
        var callReceiver = InvokeReceiver("stub", method, op.Hub?.Symbol as INamedTypeSymbol);
        code.Line(
            $"var items = {callReceiver}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)});"
        );
        code.Line($"invocation.CompleteServerStream(Encode_{op.Constant}(invocation, items));");
        code.Close();
        code.Open(
            $"private static async {Coll}.IAsyncEnumerable<{Sys}.ReadOnlyMemory<byte>> Encode_{op.Constant}({RestNs}.RestInvocation invocation, {Coll}.IAsyncEnumerable<{TypeName(op.Operation.Response)}> items)"
        );
        code.Open($"await foreach (var item in {AsyncEnum}.ConfigureAwait(items, false))");
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line("var otWriteReason = Write(invocation.Codec, payload, item);");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line($"throw new {S}.WireEncodeException(otWriteReason);");
        code.Close();
        code.Line("yield return payload.WrittenMemory.ToArray();");
        code.Close();
    }

    private static void RestClientStream(
        CodeWriter code,
        SessionOp op,
        string stubType,
        IMethodSymbol method,
        INamedTypeSymbol? callContext,
        INamedTypeSymbol? cancellationToken
    )
    {
        var requestType = TypeName(op.Operation.Request!);
        code.Line(
            $"var validator = {Di}.ServiceProviderServiceExtensions.GetService<{S}.IRequestValidator<{requestType}>>(invocation.RequestServices);"
        );
        code.Line("var incomingFault = false;");
        code.Line($"{Sys}.Exception? otValidatorFault = null;");
        code.Line("var sawEnd = false;");
        code.Open(
            $"async {Coll}.IAsyncEnumerable<{requestType}> Incoming({CancelAttr} {Threading}.CancellationToken ct)"
        );
        code.Open("if (incomingFault)");
        code.Open("if (otValidatorFault is not null)");
        code.Line(
            $"{Sys}.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(otValidatorFault);"
        );
        code.Close();
        code.Line($"throw new {S}.ProblemException({S}.ProblemCodes.InternalError);");
        code.Close();
        code.Open(
            $"await foreach (var frame in {AsyncEnum}.WithCancellation(invocation.RequestFrames, ct).ConfigureAwait(false))"
        );
        code.Line($"{requestType} item;");
        code.Line("var itemReason = Read(invocation.RequestCodec, frame.Span, out item);");
        code.Open($"if (itemReason != {Ser}.WireReason.None)");
        code.Line("incomingFault = true;");
        code.Line(
            $"var otProblem = {S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(itemReason));"
        );
        code.Line("invocation.CompleteProtocolProblem(otProblem);");
        code.Line($"throw new {S}.ProblemException(otProblem);");
        code.Close();
        code.Open("if (validator is not null)");
        code.Line($"{Coll}.IReadOnlyList<{S}.ProblemError>? validationErrors;");
        code.Open("try");
        code.Line(
            "validationErrors = await validator.ValidateAsync(item, cancellationToken).ConfigureAwait(false);"
        );
        code.Close();
        code.Open(
            $"catch ({Sys}.OperationCanceledException) when (cancellationToken.IsCancellationRequested)"
        );
        code.Line("throw;");
        code.Close();
        code.Open($"catch ({Sys}.Exception ex)");
        code.Line("incomingFault = true;");
        code.Line("otValidatorFault ??= ex;");
        code.Line("throw;");
        code.Close();
        code.Open("if (validationErrors is { Count: > 0 })");
        code.Line("incomingFault = true;");
        code.Line(
            $"var otProblem = {S}.ProblemCodes.Create(422, \"validation\", errors: validationErrors);"
        );
        code.Line("invocation.CompleteProtocolProblem(otProblem);");
        code.Line($"throw new {S}.ProblemException(otProblem);");
        code.Close();
        code.Close();
        code.Line("yield return item;");
        code.Close();
        code.Line("sawEnd = true;");
        code.Close();
        code.Line(
            $"var stub = {Di}.ServiceProviderServiceExtensions.GetRequiredService<{stubType}>(invocation.RequestServices);"
        );
        code.Line("var callContext = invocation.Context;");
        // A validator fault wins over whatever the handler throws after catching it.
        var callReceiver = InvokeReceiver("stub", method, op.Hub?.Symbol as INamedTypeSymbol);
        code.Open("try");
        code.Line(
            $"var response = await {callReceiver}.{method.Name}({InvokeArgs(op, method, callContext, cancellationToken)}).ConfigureAwait(false);"
        );
        code.Open("if (otValidatorFault is not null)");
        code.Line(
            $"{Sys}.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(otValidatorFault);"
        );
        code.Close();
        code.Open("if (incomingFault)");
        code.Line("return;");
        code.Close();
        code.Open("if (!sawEnd)");
        code.Open(
            $"await foreach (var _ in {AsyncEnum}.ConfigureAwait(Incoming(cancellationToken), false))"
        );
        code.Close();
        code.Open("if (otValidatorFault is not null)");
        code.Line(
            $"{Sys}.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(otValidatorFault);"
        );
        code.Close();
        code.Open("if (incomingFault)");
        code.Line("return;");
        code.Close();
        code.Close();
        RestCompleteUnary(code, "response");
        code.Close();
        code.Open("catch when (otValidatorFault is not null)");
        code.Line(
            $"{Sys}.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(otValidatorFault);"
        );
        code.Line("throw;");
        code.Close();
    }

    private static void RestDecodeRequest(CodeWriter code, ITypeSymbol request)
    {
        code.Line($"{TypeName(request)} request;");
        code.Line(
            "var requestReason = Read(invocation.RequestCodec, invocation.RequestBody.Span, out request);"
        );
        code.Open($"if (requestReason != {Ser}.WireReason.None)");
        code.Line(
            $"invocation.CompleteProtocolProblem({S}.ProblemCodes.Create(400, \"invalid-data\", {Ser}.WireReasonExtensions.ToCode(requestReason)));"
        );
        code.Line("return;");
        code.Close();
    }

    private static void RestValidate(CodeWriter code, string expr, ITypeSymbol request)
    {
        code.Line(
            $"var validator = {Di}.ServiceProviderServiceExtensions.GetService<{S}.IRequestValidator<{TypeName(request)}>>(invocation.RequestServices);"
        );
        code.Open("if (validator is not null)");
        code.Line(
            $"var validationErrors = await validator.ValidateAsync({expr}, cancellationToken).ConfigureAwait(false);"
        );
        code.Open("if (validationErrors is { Count: > 0 })");
        code.Line(
            $"invocation.CompleteProtocolProblem({S}.ProblemCodes.Create(422, \"validation\", errors: validationErrors));"
        );
        code.Line("return;");
        code.Close();
        code.Close();
    }

    private static void RestCompleteUnary(CodeWriter code, string name)
    {
        code.Line($"var payload = new {Buffers}.ArrayBufferWriter<byte>();");
        code.Line($"var otWriteReason = Write(invocation.Codec, payload, {name});");
        code.Open($"if (otWriteReason != {Ser}.WireReason.None)");
        code.Line($"throw new {S}.WireEncodeException(otWriteReason);");
        code.Close();
        code.Line("invocation.CompleteUnary(payload.WrittenMemory);");
    }
}
