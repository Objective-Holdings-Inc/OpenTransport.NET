using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>The OT-SES-803 nine-step REST pipeline.</summary>
public static class RestEndpointRuntime
{
    internal const string Json = "application/json";
    internal const string MessagePack = "application/msgpack";
    internal const string JsonFrames = "application/vnd.opentransport.json-frames";
    internal const string MessagePackFrames = "application/vnd.opentransport.msgpack-frames";
    internal const string ProblemJson = "application/problem+json";
    internal const string ProblemMessagePack = "application/problem+msgpack";
    internal const string BearerPrefix = "Bearer ";

    /// <summary>Runs the pipeline for one mapped REST operation (or a 405 <c>not-allowed</c> route).</summary>
    public static Task HandleAsync(
        HttpContext context,
        RestOperation operation,
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        return HandleAsync(context, operation, options, builder: null);
    }

    /// <summary>405 <c>not-allowed</c> with no <c>Allow</c> header (session-only, duplex, push, hub/client).</summary>
    public static Task NotAllowedAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return WriteRefusalAsync(context, ProblemCodes.NotAllowed, [], allow: null);
    }

    /// <summary>Answers a mapped path that serves no REST method.</summary>
    internal static Task RefuseMappedAsync(HttpContext context, RestBuilderRoutes builder) =>
        RefuseAsync(context, SelectionOf(context), builder, []);

    // The policy's finding for a routed request.
    private static RestSelection SelectionOf(HttpContext context) =>
        context.Features.Get<RestSelection>()
        ?? throw new InvalidOperationException(
            "No routing selection for an OpenTransport REST route."
        );

    // OT-SES-803 step 1 refusal: 404 unknown-operation when no route names the raw path, else 405
    // not-allowed. Its CORS headers are judged by the options that own the path, and without such an
    // owner by every one of the builder's and of the routes offered (OT-SES-832).
    private static Task RefuseAsync(
        HttpContext context,
        RestSelection selection,
        RestBuilderRoutes? builder,
        List<RestHostOptions> own
    ) =>
        WriteRefusalAsync(
            context,
            selection.Known ? ProblemCodes.NotAllowed : ProblemCodes.UnknownOperation,
            selection.Owners
                ?? [.. (builder?.ServicesOn(context.Request) ?? own).Union(selection.Offered)],
            selection.Allow
        );

    /// <summary>404 <c>unknown-operation</c> (opt-in fallback).</summary>
    public static Task UnknownOperationAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return RefuseUnknownAsync(context, []);
    }

    internal static Task RefuseUnknownAsync(HttpContext context, List<RestHostOptions> hosts) =>
        WriteRefusalAsync(context, ProblemCodes.UnknownOperation, hosts, allow: null);

    // A refusal before an operation is selected is application/problem+json whatever Accept says
    // (OT-SES-811). A preflight refused here carries no Access-Control-* header (OT-SES-832).
    private static Task WriteRefusalAsync(
        HttpContext context,
        Problem problem,
        List<RestHostOptions> hosts,
        string? allow
    )
    {
        if (!RestRoute.IsPreflight(context.Request))
        {
            _ = ApplyOrigin(context, hosts);
        }

        return WriteProblemAsync(
            context,
            problem,
            SessionCodecKind.Json,
            authenticated: false,
            allow
        );
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410 maps any throw from the validator or the handler to 500 internal-error; the exception text is not a wire value."
    )]
    internal static async Task HandleAsync(
        HttpContext context,
        RestOperation operation,
        RestHostOptions options,
        RestBuilderRoutes? builder
    )
    {
        var cancellation = context.RequestAborted;
        // Cap the body to the operation ceiling (+1) when the host left Kestrel at 30 MiB.
        var maxBody = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBody is { IsReadOnly: false })
        {
            maxBody.MaxRequestBodySize =
                operation.Descriptor.Shape == CallShape.ClientStream
                    ? options.ClientStreamLimit + 1L
                    : options.MessageLimit + 1L;
        }

        var rawPath = RestPath.RawPath(context);

        // 1. The path and the method select the operation (OT-SES-800). A routed request carries the
        // policy's finding over every route offered; a direct call is judged against this one alone.
        var requested = RestRoute.RequestedMethod(context.Request);
        var routed = builder is null
            ? null
            : context.GetEndpoint()?.Metadata.GetMetadata<RestRoute>();
        var route =
            routed
            ?? new RestRoute(
                operation.Segments,
                operation.Invoke is null ? null : operation.Method,
                options
            );
        var selection = routed is null
            ? RestSelection.Of([(route, 0)], rawPath, requested)
            : SelectionOf(context);
        if (
            !ReferenceEquals(selection.Selected, route)
            || !string.Equals(route.Method, requested, StringComparison.Ordinal)
            || operation.Invoke is not { } invoke
            || !route.TryMatch(rawPath, out var rawParameters)
        )
        {
            await RefuseAsync(context, selection, builder, [options]).ConfigureAwait(false);
            return;
        }

        if (RestRoute.IsPreflight(context.Request))
        {
            WritePreflight(context, options, operation.Method);
            return;
        }

        // From here the response depends on Origin, and an allowed one can read it, a refusal too.
        var originAllowed = ApplyOrigin(context, [options]);

        // 2. Query (OT-SES-802). Decoded keys so access%5Ftoken is token-in-url.
        if (context.Request.QueryString.HasValue)
        {
            await WriteProblemAsync(
                    context,
                    context.Request.Query.ContainsKey("access_token")
                        ? ProblemCodes.TokenInUrl
                        : ProblemCodes.QueryNotAllowed,
                    SessionCodecKind.Json,
                    authenticated: false,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        // 3. Origin / CORS (OT-SES-832).
        if (!originAllowed)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Forbidden,
                    SessionCodecKind.Json,
                    authenticated: false,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        // 4. Credentials (OT-SES-830).
        var roles = operation.Descriptor.Roles;
        if (!TryReadBearer(context, out var token, out var bearerPresent))
        {
            await WriteUnauthenticatedAsync(context).ConfigureAwait(false);
            return;
        }

        SessionPrincipal? principal = null;
        if (!bearerPresent)
        {
            if (roles is not null)
            {
                await WriteUnauthenticatedAsync(context).ConfigureAwait(false);
                return;
            }
        }
        else
        {
            CredentialValidation outcome;
            try
            {
                outcome = await options
                    .Validator.ValidateAsync(token!, options.TimeProvider.GetUtcNow(), cancellation)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (GetLogger(context) is { } logger)
                {
                    RestLog.CredentialValidationFailed(
                        logger,
                        operation.Descriptor.Key,
                        ex.GetType().FullName ?? ex.GetType().Name
                    );
                }

                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        SessionCodecKind.Json,
                        authenticated: false,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (!outcome.Accepted || outcome.Principal is null)
            {
                await WriteUnauthenticatedAsync(context).ConfigureAwait(false);
                return;
            }

            principal = outcome.Principal;
            context.Response.Headers.CacheControl = "no-store";
        }

        // 5. Media types (OT-SES-810, 811).
        if (
            !TryNegotiate(
                context,
                operation,
                out var requestCodec,
                out var responseCodec,
                out var mediaProblem
            )
        )
        {
            await WriteProblemAsync(
                    context,
                    mediaProblem!,
                    SessionCodecKind.Json,
                    principal is not null,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        // 6. Path parameters (OT-SES-801).
        var slots = new SlotValue[operation.Descriptor.Parameters.Count];
        for (var i = 0; i < slots.Length; i++)
        {
            var raw = rawParameters![i];
            var decode = RestPath.DecodeSegment(raw.AsSpan(), out var utf8);
            if (decode != WireReason.None)
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.Create(400, "invalid-data", decode.ToCode()),
                        responseCodec,
                        principal is not null,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            var parse = RestPath.ParseSlot(
                operation.Descriptor.Parameters[i].Kind,
                utf8,
                out var slot
            );
            if (parse != WireReason.None || slot is null)
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.Create(400, "invalid-data", parse.ToCode()),
                        responseCodec,
                        principal is not null,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            slots[i] = slot;
        }

        // 7. Authorization (OT-SES-312; default is SessionPrincipal.HoldsAny).
        // OT-SES-316 before OT-SES-312: step 4 already returned 401 when roles is non-null and no bearer was accepted.
        // Fail closed: deny or throw never reaches the handler.
        bool authorized;
        try
        {
            authorized = await options
                .Authorizer.AuthorizeAsync(principal, operation.Descriptor, cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.AuthorizationFailed(logger, operation.Descriptor.Key, ex);
            }

            await WriteProblemAsync(
                    context,
                    ProblemCodes.InternalError,
                    responseCodec,
                    principal is not null,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        if (!authorized)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Forbidden,
                    responseCodec,
                    principal is not null,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        // 8. Body (OT-SES-810, 812, 950).
        if (options.IsDraining?.Invoke() == true)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Unavailable,
                    responseCodec,
                    principal is not null,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        // Per-call rate limit runs after authentication and role authorization, before body reading and handler execution.
        var rateLimiter = ResolveRateLimiter(options, context.RequestServices);
        if (rateLimiter is not null)
        {
            bool allowed;
            try
            {
                allowed = await rateLimiter
                    .AllowAsync(
                        new CallRateLimitContext(
                            operation.Descriptor,
                            principal,
                            context.Connection.RemoteIpAddress,
                            CallTransportKind.Rest,
                            responseCodec
                        ),
                        cancellation
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (GetLogger(context) is { } logger)
                {
                    RestLog.RateLimiterFailed(logger, operation.Descriptor.Key, ex);
                }

                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        responseCodec,
                        principal is not null,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (!allowed)
            {
                cancellation.ThrowIfCancellationRequested();
                await WriteProblemAsync(
                        context,
                        ProblemCodes.TooManyCalls,
                        responseCodec,
                        principal is not null,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            cancellation.ThrowIfCancellationRequested();
        }

        ReadOnlyMemory<byte> requestBody = ReadOnlyMemory<byte>.Empty;
        IAsyncEnumerable<ReadOnlyMemory<byte>> requestFrames = RestInvocation.EmptyRequestFrames;
        var streamState = new ClientStreamState();
        if (NeedsRequestBody(operation))
        {
            // Lift Kestrel's wire-framing-inclusive cap once auth, authz, draining and rate
            // limiting have passed; ReadFramesAsync / ReadBodyAsync enforce decoded byte limits.
            if (maxBody is { IsReadOnly: false })
            {
                maxBody.MaxRequestBodySize = null;
            }

            if (operation.Descriptor.Shape == CallShape.ClientStream)
            {
                if (
                    context.Request.ContentLength is > 0 and var length
                    && length > options.ClientStreamLimit
                )
                {
                    await WriteProblemAsync(
                            context,
                            ProblemCodes.PayloadTooLarge,
                            responseCodec,
                            principal is not null,
                            allow: null
                        )
                        .ConfigureAwait(false);
                    return;
                }

                requestFrames = ReadFramesAsync(
                    context,
                    options.MessageLimit,
                    options.ClientStreamLimit,
                    streamState,
                    cancellation
                );
            }
            else
            {
                var body = await ReadBodyAsync(context, options.MessageLimit, cancellation)
                    .ConfigureAwait(false);
                if (body.Problem is not null)
                {
                    await WriteProblemAsync(
                            context,
                            body.Problem,
                            responseCodec,
                            principal is not null,
                            allow: null
                        )
                        .ConfigureAwait(false);
                    return;
                }

                requestBody = body.Bytes;
            }
        }

        // 9. Validation & handler (OT-SES-315, 820, 831, 840).
        var callContext = new CallContext(
            operation.Descriptor.Key,
            principal,
            CallTransportKind.Rest,
            responseCodec,
            context.Connection.RemoteIpAddress
        );
        try
        {
            await RunCallScopeInitializersAsync(context.RequestServices, callContext, cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never offered to the exception mapper, and a ProblemException here is not an
            // application problem.
            if (GetLogger(context) is { } logger)
            {
                RestLog.CallScopeInitializerFailed(logger, operation.Descriptor.Key, ex);
            }

            await WriteProblemAsync(
                    context,
                    ProblemCodes.InternalError,
                    responseCodec,
                    principal is not null,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        var invocation = new RestInvocation(
            slots,
            principal,
            requestCodec,
            responseCodec,
            callContext,
            requestBody,
            requestFrames,
            context.RequestServices
        );
        try
        {
            await invoke(invocation, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (ProblemException ex)
        {
            if (invocation.Completion == RestCompletion.None)
            {
                invocation.CompleteProblem(
                    ProblemCodes.FilterHandlerProblem(operation.Descriptor, ex.Problem)
                );
            }
            else if (GetLogger(context) is { } logger)
            {
                // The call is already answered: the throw is only logged.
                RestLog.UnhandledException(logger, operation.Descriptor.Key, ex);
            }
        }
        catch (Exception ex)
        {
            // A throw after the handler completed is still observed; it does not replace the answer.
            var willWriteProblem = invocation.Completion == RestCompletion.None;
            var mapped = await MapRestExceptionAsync(
                    context,
                    options,
                    operation.Descriptor,
                    callContext,
                    ex,
                    cancellation,
                    willWriteProblem
                )
                .ConfigureAwait(false);
            if (willWriteProblem)
            {
                invocation.CompleteProblem(mapped);
            }
        }

        if (
            operation.Descriptor.Shape == CallShape.ClientStream
            && NeedsRequestBody(operation)
            && invocation.Completion == RestCompletion.Unary
            && streamState.Fault is null
            && !streamState.SawEnd
        )
        {
            try
            {
                await foreach (
                    var _ in requestFrames.WithCancellation(cancellation).ConfigureAwait(false)
                ) { }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ProblemException ex)
            {
                streamState.Fault ??= ex.Problem;
            }
            catch
            {
                streamState.Fault ??= ProblemCodes.Create(400, "invalid-data");
            }
        }

        if (streamState.Fault is { } fault)
        {
            await WriteProblemAsync(
                    context,
                    fault,
                    responseCodec,
                    principal is not null,
                    allow: null,
                    operationKey: operation.Descriptor.Key
                )
                .ConfigureAwait(false);
            return;
        }

        await WriteInvocationAsync(
                context,
                options,
                operation.Descriptor,
                callContext,
                invocation,
                responseCodec,
                principal is not null,
                cancellation
            )
            .ConfigureAwait(false);
    }

    private static async Task WriteInvocationAsync(
        HttpContext context,
        RestHostOptions options,
        OperationDescriptor descriptor,
        CallContext callContext,
        RestInvocation invocation,
        SessionCodecKind codec,
        bool authenticated,
        CancellationToken cancellation
    )
    {
        switch (invocation.Completion)
        {
            case RestCompletion.Problem:
                await WriteProblemAsync(
                        context,
                        ProblemCodes.FilterHandlerProblem(descriptor, invocation.Problem),
                        codec,
                        authenticated,
                        allow: null,
                        operationKey: descriptor.Key
                    )
                    .ConfigureAwait(false);
                return;
            case RestCompletion.ProtocolProblem:
                await WriteProblemAsync(
                        context,
                        ProblemCodes.IsProtocolTableProblem(invocation.Problem)
                            ? invocation.Problem!
                            : ProblemCodes.InternalError,
                        codec,
                        authenticated,
                        allow: null,
                        operationKey: descriptor.Key
                    )
                    .ConfigureAwait(false);
                return;
            case RestCompletion.Unary:
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = UnaryMedia(codec);
                if (authenticated)
                {
                    context.Response.Headers.CacheControl = "no-store";
                }

                await context
                    .Response.Body.WriteAsync(invocation.UnaryPayload, cancellation)
                    .ConfigureAwait(false);
                return;
            case RestCompletion.ServerStream:
                if (descriptor.Shape == CallShape.ClientStream)
                {
                    if (GetLogger(context) is { } logger)
                    {
                        RestLog.InvalidInvocationCompletion(
                            logger,
                            descriptor.Key,
                            invocation.Completion
                        );
                    }

                    await WriteProblemAsync(
                            context,
                            ProblemCodes.InternalError,
                            codec,
                            authenticated,
                            allow: null
                        )
                        .ConfigureAwait(false);
                    return;
                }

                await WriteServerStreamAsync(
                        context,
                        options,
                        descriptor,
                        callContext,
                        invocation.ServerStream!,
                        codec,
                        authenticated,
                        cancellation
                    )
                    .ConfigureAwait(false);
                return;
            default:
                if (GetLogger(context) is { } fallbackLogger)
                {
                    RestLog.InvalidInvocationCompletion(
                        fallbackLogger,
                        descriptor.Key,
                        invocation.Completion
                    );
                }

                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        codec,
                        authenticated,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-820 maps a throw after the first item to a PROBLEM frame; the exception text is not a wire value."
    )]
    private static async Task WriteServerStreamAsync(
        HttpContext context,
        RestHostOptions options,
        OperationDescriptor descriptor,
        CallContext callContext,
        IAsyncEnumerable<ReadOnlyMemory<byte>> items,
        SessionCodecKind codec,
        bool authenticated,
        CancellationToken cancellation
    )
    {
        IAsyncEnumerator<ReadOnlyMemory<byte>>? enumerator = null;
        try
        {
            bool hasFirst;
            try
            {
                enumerator = items.GetAsyncEnumerator(cancellation);
                hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (ProblemException ex)
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.FilterHandlerProblem(descriptor, ex.Problem),
                        codec,
                        authenticated,
                        allow: null,
                        operationKey: descriptor.Key
                    )
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                var mapped = await MapRestExceptionAsync(
                        context,
                        options,
                        descriptor,
                        callContext,
                        ex,
                        cancellation
                    )
                    .ConfigureAwait(false);
                await WriteProblemAsync(
                        context,
                        mapped,
                        codec,
                        authenticated,
                        allow: null,
                        operationKey: descriptor.Key
                    )
                    .ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = FramesMedia(codec);
            if (authenticated)
            {
                context.Response.Headers.CacheControl = "no-store";
            }

            var output = new ArrayBufferWriter<byte>();
            if (hasFirst)
            {
                if (
                    !await WriteMessageFrameAsync(
                            context,
                            descriptor,
                            output,
                            enumerator.Current,
                            cancellation
                        )
                        .ConfigureAwait(false)
                )
                {
                    return;
                }
            }

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (ProblemException ex)
                {
                    await WriteProblemFrameAsync(
                            context,
                            descriptor,
                            codec,
                            ProblemCodes.FilterHandlerProblem(descriptor, ex.Problem),
                            cancellation
                        )
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    var mapped = await MapRestExceptionAsync(
                            context,
                            options,
                            descriptor,
                            callContext,
                            ex,
                            cancellation
                        )
                        .ConfigureAwait(false);
                    await WriteProblemFrameAsync(context, descriptor, codec, mapped, cancellation)
                        .ConfigureAwait(false);
                    return;
                }

                if (!hasNext)
                {
                    break;
                }

                if (
                    !await WriteMessageFrameAsync(
                            context,
                            descriptor,
                            output,
                            enumerator.Current,
                            cancellation
                        )
                        .ConfigureAwait(false)
                )
                {
                    return;
                }
            }

            try
            {
                output.Clear();
                FrameCodec.Write(output, SessionFrame.End);
                await context
                    .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AbortFailedWrite(context, descriptor, ex);
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void AbortFailedWrite(
        HttpContext context,
        OperationDescriptor descriptor,
        Exception exception
    )
    {
        if (GetLogger(context) is { } logger)
        {
            RestLog.ResponseWriteFailed(logger, descriptor.Key, exception);
        }

        context.Abort();
    }

    // False when the write failed and the response was aborted.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed response write is logged and the response aborted."
    )]
    private static async Task<bool> WriteMessageFrameAsync(
        HttpContext context,
        OperationDescriptor descriptor,
        ArrayBufferWriter<byte> output,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellation
    )
    {
        try
        {
            output.Clear();
            FrameCodec.Write(output, new SessionFrame(FrameType.Message, payload));
            await context
                .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AbortFailedWrite(context, descriptor, ex);
            return false;
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed response write is logged and the response aborted."
    )]
    private static async Task WriteProblemFrameAsync(
        HttpContext context,
        OperationDescriptor descriptor,
        SessionCodecKind codec,
        Problem problem,
        CancellationToken cancellation
    )
    {
        var encoded = ProblemCodes.EncodeOrInternal(codec, problem);
        ReportDowngrade(context, descriptor.Key, problem, encoded.Problem);
        var payload = encoded.Payload;
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(output, new SessionFrame(FrameType.Problem, payload));
        try
        {
            await context
                .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AbortFailedWrite(context, descriptor, ex);
        }
    }

    private static IOpenTransportRateLimiter? ResolveRateLimiter(
        RestHostOptions options,
        IServiceProvider? services
    ) =>
        options.RateLimiter
        ?? services?.GetService(typeof(IOpenTransportRateLimiter)) as IOpenTransportRateLimiter;

    private static ILogger? GetLogger(HttpContext context) =>
        (
            context.RequestServices?.GetService(typeof(ILoggerFactory)) as ILoggerFactory
        )?.CreateLogger("OpenTransport.Session.Rest");

    private static async ValueTask<Problem> MapRestExceptionAsync(
        HttpContext context,
        RestHostOptions options,
        OperationDescriptor descriptor,
        CallContext callContext,
        Exception exception,
        CancellationToken cancellation,
        bool willWriteProblem = true
    )
    {
        ExceptionMappingOutcome outcome;
        try
        {
            outcome = await ExceptionMapping
                .MapWithOutcomeAsync(
                    () => ResolveExceptionMapper(options, context.RequestServices),
                    descriptor,
                    callContext,
                    exception,
                    cancellation,
                    willWriteProblem
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The mapper gave up on the aborted request's token: what it was given is still logged.
            if (GetLogger(context) is { } aborted)
            {
                RestLog.UnhandledException(aborted, descriptor.Key, exception);
            }

            if (willWriteProblem)
            {
                throw;
            }

            return ProblemCodes.InternalError;
        }

        if (!outcome.MapperFound)
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.UnhandledException(logger, descriptor.Key, exception);
            }
        }
        else if (outcome.MapperException is not null)
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.ExceptionMapperFailed(logger, descriptor.Key, outcome.MapperException);
                RestLog.UnhandledException(logger, descriptor.Key, exception);
            }
        }
        else if (outcome.ResultCollapsed)
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.ExceptionMapperResultCollapsed(logger, descriptor.Key, exception);
            }
        }

        return outcome.Problem;
    }

    private static IOpenTransportExceptionMapper? ResolveExceptionMapper(
        RestHostOptions options,
        IServiceProvider? services
    ) =>
        options.ExceptionMapper
        ?? services?.GetService(typeof(IOpenTransportExceptionMapper))
            as IOpenTransportExceptionMapper;

    private static bool TryNegotiate(
        HttpContext context,
        RestOperation operation,
        out SessionCodecKind requestCodec,
        out SessionCodecKind responseCodec,
        out Problem? problem
    )
    {
        requestCodec = SessionCodecKind.Json;
        responseCodec = SessionCodecKind.Json;
        problem = null;
        var responseRow = ResponseRow(operation.Descriptor.Shape);
        if (!TryAccept(context, responseRow, out responseCodec, out problem))
        {
            return false;
        }

        var method = operation.Method;
        if (method is "GET" or "DELETE")
        {
            if (HasRequestBody(context.Request))
            {
                problem = ProblemCodes.InvalidData;
                return false;
            }

            return true;
        }

        var requestRow = RequestRow(operation.Descriptor.Shape);
        if (!TryContentType(context, requestRow, out requestCodec, out problem))
        {
            return false;
        }

        return true;
    }

    private static bool TryAccept(
        HttpContext context,
        (string Json, string MessagePack) row,
        out SessionCodecKind codec,
        out Problem? problem
    )
    {
        codec = SessionCodecKind.Json;
        problem = null;
        var values = context.Request.Headers.Accept;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count != 1)
        {
            problem = ProblemCodes.UnsupportedMediaType;
            return false;
        }

        var accept = values[0] ?? string.Empty;
        if (accept.Length == 0 || accept == "*/*")
        {
            return true;
        }

        if (string.Equals(accept, row.Json, StringComparison.Ordinal))
        {
            codec = SessionCodecKind.Json;
            return true;
        }

        if (string.Equals(accept, row.MessagePack, StringComparison.Ordinal))
        {
            codec = SessionCodecKind.MessagePack;
            return true;
        }

        problem = ProblemCodes.UnsupportedMediaType;
        return false;
    }

    private static bool TryContentType(
        HttpContext context,
        (string Json, string MessagePack) row,
        out SessionCodecKind codec,
        out Problem? problem
    )
    {
        codec = SessionCodecKind.Json;
        problem = null;
        var values = context.Request.Headers.ContentType;
        if (values.Count != 1)
        {
            problem = ProblemCodes.UnsupportedMediaType;
            return false;
        }

        var type = values[0] ?? string.Empty;
        if (string.Equals(type, row.Json, StringComparison.Ordinal))
        {
            codec = SessionCodecKind.Json;
            return true;
        }

        if (string.Equals(type, row.MessagePack, StringComparison.Ordinal))
        {
            codec = SessionCodecKind.MessagePack;
            return true;
        }

        problem = ProblemCodes.UnsupportedMediaType;
        return false;
    }

    private static (string Json, string MessagePack) ResponseRow(CallShape shape) =>
        shape == CallShape.ServerStream ? (JsonFrames, MessagePackFrames) : (Json, MessagePack);

    private static (string Json, string MessagePack) RequestRow(CallShape shape) =>
        shape == CallShape.ClientStream ? (JsonFrames, MessagePackFrames) : (Json, MessagePack);

    private static bool NeedsRequestBody(RestOperation operation) =>
        operation.Method is "POST" or "PATCH";

    private static bool HasRequestBody(HttpRequest request)
    {
        // HTTP/2 DATA may omit Content-Length and Transfer-Encoding (OT-SES-810).
        var detection = request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>();
        if (detection is not null)
        {
            return detection.CanHaveBody;
        }

        return request.ContentLength is > 0 || request.Headers.TransferEncoding.Count > 0;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A truncated or aborted body is 400 invalid-data; the exception text is not a wire value."
    )]
    private static async Task<(byte[] Bytes, Problem? Problem)> ReadBodyAsync(
        HttpContext context,
        int messageLimit,
        CancellationToken cancellation
    )
    {
        if (context.Request.ContentLength is > 0 and var length && length > messageLimit)
        {
            return ([], ProblemCodes.PayloadTooLarge);
        }

        var reader = context.Request.BodyReader;
        var buffer = new ArrayBufferWriter<byte>();
        while (true)
        {
            ReadResult result;
            try
            {
                result = await reader.ReadAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (BadHttpRequestException ex)
                when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return ([], ProblemCodes.PayloadTooLarge);
            }
            catch
            {
                return ([], ProblemCodes.Create(400, "invalid-data"));
            }

            var span = result.Buffer;
            if (buffer.WrittenCount + span.Length > messageLimit)
            {
                try
                {
                    reader.AdvanceTo(span.End);
                }
                catch (BadHttpRequestException ex)
                    when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
                {
                    return ([], ProblemCodes.PayloadTooLarge);
                }
                catch
                {
                    return ([], ProblemCodes.PayloadTooLarge);
                }

                return ([], ProblemCodes.PayloadTooLarge);
            }

            foreach (var segment in span)
            {
                var dest = buffer.GetSpan(segment.Length);
                segment.Span.CopyTo(dest);
                buffer.Advance(segment.Length);
            }

            try
            {
                reader.AdvanceTo(span.End);
            }
            catch (BadHttpRequestException ex)
                when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return ([], ProblemCodes.PayloadTooLarge);
            }
            catch
            {
                return ([], ProblemCodes.Create(400, "invalid-data"));
            }

            if (result.IsCompleted)
            {
                break;
            }
        }

        return (buffer.WrittenMemory.ToArray(), null);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A truncated or aborted body is 400 invalid-data; the exception text is not a wire value."
    )]
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        HttpContext context,
        int messageLimit,
        long streamLimit,
        ClientStreamState state,
        [EnumeratorCancellation] CancellationToken cancellation = default
    )
    {
        if (state.Fault is { } existingFault)
        {
            throw new ProblemException(existingFault);
        }

        if (state.SawEnd)
        {
            yield break;
        }

        var reader = context.Request.BodyReader;
        var buffered = state.UnconsumedBuffered;
        while (true)
        {
            ReadResult result;
            try
            {
                result = await reader.ReadAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (BadHttpRequestException ex)
                when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                state.Fault ??= ProblemCodes.PayloadTooLarge;
                throw new ProblemException(ProblemCodes.PayloadTooLarge);
            }
            catch
            {
                var problem = ProblemCodes.Create(400, "invalid-data");
                state.Fault ??= problem;
                throw new ProblemException(problem);
            }

            var buffer = result.Buffer;
            var newlyRead = buffer.Length - buffered;
            if (newlyRead > 0)
            {
                state.TotalBytes += newlyRead;
                if (state.TotalBytes > streamLimit)
                {
                    state.Fault ??= ProblemCodes.PayloadTooLarge;
                    state.UnconsumedBuffered = 0;
                    AdvanceReader(reader, buffer.End, buffer.End, state);
                    throw new ProblemException(ProblemCodes.PayloadTooLarge);
                }
            }

            if (state.SawEndFrame)
            {
                if (buffer.Length > 0)
                {
                    var problem = ProblemCodes.Create(
                        400,
                        "invalid-data",
                        FrameReason.FrameLength.ToCode()
                    );
                    state.Fault ??= problem;
                    state.UnconsumedBuffered = 0;
                    AdvanceReader(reader, buffer.End, buffer.End, state);
                    throw new ProblemException(problem);
                }

                buffered = 0;
                state.UnconsumedBuffered = 0;
                AdvanceReader(reader, buffer.End, buffer.End, state);
                if (result.IsCompleted)
                {
                    state.SawEnd = true;
                    yield break;
                }

                continue;
            }

            var yielded = false;
            while (buffer.Length > 0)
            {
                var parsed = TryReadFrameFromSequence(
                    buffer,
                    messageLimit,
                    result.IsCompleted,
                    out var frame,
                    out var consumed,
                    out var fault
                );
                if (fault is not null)
                {
                    state.Fault ??= fault;
                    state.UnconsumedBuffered = 0;
                    AdvanceReader(reader, buffer.End, buffer.End, state);
                    throw new ProblemException(fault);
                }

                if (!parsed)
                {
                    break;
                }

                buffer = buffer.Slice(consumed);
                if (frame!.Type == FrameType.Message)
                {
                    buffered = buffer.Length;
                    state.UnconsumedBuffered = buffered;
                    AdvanceReader(reader, buffer.Start, buffer.Start, state);
                    yield return frame.Payload;
                    yielded = true;
                    break;
                }

                if (frame.Type == FrameType.End)
                {
                    state.SawEndFrame = true;
                    if (buffer.Length > 0)
                    {
                        var problem = ProblemCodes.Create(
                            400,
                            "invalid-data",
                            FrameReason.FrameLength.ToCode()
                        );
                        state.Fault ??= problem;
                        state.UnconsumedBuffered = 0;
                        AdvanceReader(reader, buffer.End, buffer.End, state);
                        throw new ProblemException(problem);
                    }

                    break;
                }

                var orderProblem = ProblemCodes.Create(
                    400,
                    "invalid-data",
                    FrameReason.FrameOrder.ToCode()
                );
                state.Fault ??= orderProblem;
                state.UnconsumedBuffered = 0;
                AdvanceReader(reader, buffer.End, buffer.End, state);
                throw new ProblemException(orderProblem);
            }

            if (yielded)
            {
                continue;
            }

            if (result.IsCompleted)
            {
                buffered = 0;
                state.UnconsumedBuffered = 0;
                if (!state.SawEndFrame)
                {
                    var problem = ProblemCodes.Create(400, "invalid-data", "missing-end");
                    state.Fault ??= problem;
                    AdvanceReader(reader, buffer.End, buffer.End, state);
                    throw new ProblemException(problem);
                }

                AdvanceReader(reader, buffer.End, buffer.End, state);
                state.SawEnd = true;
                yield break;
            }

            buffered = buffer.Length;
            state.UnconsumedBuffered = buffered;
            AdvanceReader(reader, buffer.Start, buffer.End, state);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A truncated or aborted body is 400 invalid-data; the exception text is not a wire value."
    )]
    private static void AdvanceReader(
        PipeReader reader,
        SequencePosition consumed,
        SequencePosition examined,
        ClientStreamState state
    )
    {
        try
        {
            reader.AdvanceTo(consumed, examined);
        }
        catch (BadHttpRequestException ex)
            when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            state.Fault ??= ProblemCodes.PayloadTooLarge;
            throw new ProblemException(state.Fault);
        }
        catch
        {
            var problem = ProblemCodes.Create(400, "invalid-data");
            state.Fault ??= problem;
            throw new ProblemException(state.Fault);
        }
    }

    private sealed class ClientStreamState
    {
        internal Problem? Fault;
        internal bool SawEndFrame;
        internal bool SawEnd;
        internal long TotalBytes;
        internal long UnconsumedBuffered;
    }

    private static bool TryReadFrameFromSequence(
        ReadOnlySequence<byte> buffer,
        int messageLimit,
        bool isCompleted,
        out SessionFrame? frame,
        out int consumed,
        out Problem? fault
    )
    {
        frame = null;
        consumed = 0;
        fault = null;

        if (buffer.IsSingleSegment)
        {
            var reason = FrameCodec.TryRead(
                buffer.FirstSpan,
                SessionTransportKind.WebSocket,
                messageLimit,
                out frame,
                out consumed
            );
            return JudgeFrameReason(reason, frame, isCompleted, out fault);
        }

        Span<byte> header = stackalloc byte[9];
        var headerLen = (int)Math.Min(header.Length, buffer.Length);
        buffer.Slice(0, headerLen).CopyTo(header);
        var headerReason = FrameCodec.TryRead(
            header[..headerLen],
            SessionTransportKind.WebSocket,
            messageLimit,
            out frame,
            out consumed
        );
        if (headerReason != FrameReason.UnderRead)
        {
            return JudgeFrameReason(headerReason, frame, isCompleted, out fault);
        }

        var offset = 1;
        var varintReason = SessionVarint.TryRead(
            header[..headerLen],
            ref offset,
            out var payloadLen
        );
        if (varintReason != FrameReason.None)
        {
            return JudgeFrameReason(varintReason, null, isCompleted, out fault);
        }

        var frameLen = offset + (int)payloadLen;
        if (buffer.Length < frameLen)
        {
            return JudgeFrameReason(FrameReason.UnderRead, null, isCompleted, out fault);
        }

        var rented = ArrayPool<byte>.Shared.Rent(frameLen);
        try
        {
            buffer.Slice(0, frameLen).CopyTo(rented);
            var reason = FrameCodec.TryRead(
                rented.AsSpan(0, frameLen),
                SessionTransportKind.WebSocket,
                messageLimit,
                out frame,
                out consumed
            );
            return JudgeFrameReason(reason, frame, isCompleted, out fault);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool JudgeFrameReason(
        FrameReason reason,
        SessionFrame? frame,
        bool isCompleted,
        out Problem? fault
    )
    {
        fault = null;
        if (reason == FrameReason.None && frame is not null)
        {
            return true;
        }

        if (reason == FrameReason.UnderRead && !isCompleted)
        {
            return false;
        }

        if (reason == FrameReason.FrameTooLarge)
        {
            fault = ProblemCodes.PayloadTooLarge;
            return false;
        }

        var detail = reason == FrameReason.None ? "frame-order" : reason.ToCode();
        fault = ProblemCodes.Create(400, "invalid-data", detail);
        return false;
    }

    private static bool TryReadBearer(HttpContext context, out string? token, out bool present)
    {
        token = null;
        present = false;
        var values = context.Request.Headers.Authorization;
        if (values.Count == 0)
        {
            return true;
        }

        present = true;
        if (values.Count != 1)
        {
            return false;
        }

        var header = values[0] ?? string.Empty;
        if (!header.StartsWith(BearerPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = header[BearerPrefix.Length..];
        if (candidate.Length == 0 || !IsB64Token(candidate))
        {
            return false;
        }

        var utf8 = Encoding.UTF8.GetByteCount(candidate);
        if (utf8 is < 1 or > SessionLimits.TokenUtf8Bytes)
        {
            return false;
        }

        token = candidate;
        return true;
    }

    private static bool IsB64Token(string value)
    {
        foreach (var c in value)
        {
            if (
                c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                || c is '-' or '.' or '_' or '~' or '+' or '/' or '='
            )
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool OriginAllowed(IReadOnlyList<string> allowed, string origin)
    {
        foreach (var candidate in allowed)
        {
            if (string.Equals(candidate, origin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void WritePreflight(HttpContext context, RestHostOptions options, string method)
    {
        var origin =
            context.Request.Headers.Origin.Count == 1 ? context.Request.Headers.Origin[0] : null;
        if (origin is null || !OriginAllowed(options.AllowedOrigins, origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlAllowMethods = method;
        context.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type, Accept";
        context.Response.Headers.AccessControlExposeHeaders = "Allow, WWW-Authenticate";
        context.Response.Headers.Append("Vary", "Origin");
    }

    // Marks an actual response as dependent on Origin and attaches the CORS headers for an allowed
    // one (OT-SES-832). False, with no CORS header, unless every one of the hosts allows the origin.
    private static bool ApplyOrigin(HttpContext context, List<RestHostOptions> hosts)
    {
        context.Response.Headers.Append("Vary", "Origin");
        var origins = context.Request.Headers.Origin;
        if (origins.Count == 0)
        {
            return true;
        }

        if (origins.Count != 1 || origins[0] is not { } origin || hosts.Count == 0)
        {
            return false;
        }

        foreach (var host in hosts)
        {
            if (!OriginAllowed(host.AllowedOrigins, origin))
            {
                return false;
            }
        }

        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlExposeHeaders = "Allow, WWW-Authenticate";
        return true;
    }

    private static Task WriteUnauthenticatedAsync(HttpContext context)
    {
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return WriteProblemAsync(
            context,
            ProblemCodes.Unauthenticated,
            SessionCodecKind.Json,
            authenticated: false,
            allow: null
        );
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        Problem problem,
        SessionCodecKind codec,
        bool authenticated,
        string? allow,
        string? operationKey = null
    )
    {
        var encoded = ProblemCodes.EncodeOrInternal(codec, problem);
        ReportDowngrade(context, operationKey, problem, encoded.Problem);
        context.Response.StatusCode = encoded.Problem.Status;

        context.Response.ContentType =
            codec == SessionCodecKind.MessagePack ? ProblemMessagePack : ProblemJson;
        if (allow is not null)
        {
            context.Response.Headers.Allow = allow;
        }

        if (authenticated)
        {
            context.Response.Headers.CacheControl = "no-store";
        }

        await context.Response.Body.WriteAsync(encoded.Payload).ConfigureAwait(false);
    }

    // A problem raised for an operation that could not be sent as written is logged with its key.
    private static void ReportDowngrade(
        HttpContext context,
        string? operationKey,
        Problem requested,
        Problem sent
    )
    {
        if (
            operationKey is not null
            && ProblemCodes.IsDowngrade(requested, sent)
            && GetLogger(context) is { } logger
        )
        {
            RestLog.ProblemDowngraded(logger, operationKey);
        }
    }

    private static async ValueTask RunCallScopeInitializersAsync(
        IServiceProvider? services,
        CallContext callContext,
        CancellationToken cancellationToken
    )
    {
        if (
            services?.GetService(typeof(IEnumerable<IOpenTransportCallScopeInitializer>))
            is not IEnumerable<IOpenTransportCallScopeInitializer> initializers
        )
        {
            return;
        }

        foreach (var initializer in initializers)
        {
            if (initializer is null)
            {
                continue;
            }

            await initializer
                .InitializeAsync(services, callContext, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string UnaryMedia(SessionCodecKind codec) =>
        codec == SessionCodecKind.MessagePack ? MessagePack : Json;

    private static string FramesMedia(SessionCodecKind codec) =>
        codec == SessionCodecKind.MessagePack ? MessagePackFrames : JsonFrames;
}
