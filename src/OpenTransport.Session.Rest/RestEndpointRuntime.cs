using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
        return HandleCoreAsync(context, operation, options);
    }

    /// <summary>405 <c>not-allowed</c> with no <c>Allow</c> header (session-only, duplex, push, hub/client).</summary>
    public static Task NotAllowedAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return WriteProblemAsync(
            context,
            ProblemCodes.NotAllowed,
            SessionCodecKind.Json,
            authenticated: false,
            allow: null
        );
    }

    /// <summary>404 <c>unknown-operation</c> (opt-in fallback).</summary>
    public static Task UnknownOperationAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return WriteProblemAsync(
            context,
            ProblemCodes.UnknownOperation,
            SessionCodecKind.Json,
            authenticated: false,
            allow: null
        );
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410 maps any throw from the validator or the handler to 500 internal-error; the exception text is not a wire value."
    )]
    private static async Task HandleCoreAsync(
        HttpContext context,
        RestOperation operation,
        RestHostOptions options
    )
    {
        var requestAborted = context.RequestAborted;
        var cancellation = requestAborted;
        // Cap the body to the operation ceiling (+1) when the host left Kestrel at 30 MiB.
        var maxBody = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBody is { IsReadOnly: false })
        {
            maxBody.MaxRequestBodySize =
                operation.Descriptor.Shape == CallShape.ClientStream
                    ? options.ClientStreamLimit + 1L
                    : options.MessageLimit + 1L;
        }

        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            rawTarget =
                (context.Request.Path.Value ?? "/") + (context.Request.QueryString.Value ?? "");
        }

        var rawPath = RestPath.StripQueryAndFragment(rawTarget);
        var pathBase = context.Request.PathBase.Value;
        rawPath = RestPath.StripPathBase(rawPath, pathBase);

        // 1. Path names this route (case-sensitive raw target); then method / preflight.
        if (!RestPath.TryMatch(rawPath, operation.Segments, out var rawParameters))
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.UnknownOperation,
                    SessionCodecKind.Json,
                    authenticated: false,
                    allow: null
                )
                .ConfigureAwait(false);
            return;
        }

        if (operation.Invoke is null)
        {
            await NotAllowedAsync(context).ConfigureAwait(false);
            return;
        }

        var method = context.Request.Method;
        if (!string.Equals(method, operation.Method, StringComparison.Ordinal))
        {
            if (
                HttpMethods.IsOptions(method)
                && context.Request.Headers.ContainsKey("Access-Control-Request-Method")
            )
            {
                WritePreflight(context, options, operation.Method);
                return;
            }

            await WriteProblemAsync(
                    context,
                    ProblemCodes.NotAllowed,
                    SessionCodecKind.Json,
                    authenticated: false,
                    allow: operation.Method
                )
                .ConfigureAwait(false);
            return;
        }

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
        var origin =
            context.Request.Headers.Origin.Count == 1 ? (string?)context.Request.Headers.Origin[0]
            : context.Request.Headers.Origin.Count > 1 ? "\0"
            : null;
        if (origin is not null)
        {
            if (origin == "\0" || !OriginAllowed(options.AllowedOrigins, origin))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await WriteProblemAsync(
                        context,
                        ProblemCodes.Forbidden,
                        SessionCodecKind.Json,
                        authenticated: false,
                        allow: null,
                        statusAlreadySet: true
                    )
                    .ConfigureAwait(false);
                return;
            }

            AttachCors(context, origin);
        }

        // 4. Credentials (OT-SES-830).
        var roles = operation.Descriptor.Roles;
        if (!TryReadBearer(context, out var token, out var bearerPresent))
        {
            await WriteUnauthenticatedAsync(context, origin).ConfigureAwait(false);
            return;
        }

        SessionPrincipal? principal = null;
        var responseCodec = SessionCodecKind.Json;
        RestActiveCall? activeCall = null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            if (!bearerPresent)
            {
                if (roles is not null)
                {
                    await WriteUnauthenticatedAsync(context, origin).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                var acceptedTimestamp = options.TimeProvider.GetTimestamp();
                var validateNow = options.TimeProvider.GetUtcNow();
                activeCall = options.TrackPending();
                CredentialValidation outcome;
                try
                {
                    outcome = await options
                        .Validator.ValidateAsync(token!, validateNow, requestAborted)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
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
                    await WriteUnauthenticatedAsync(context, origin).ConfigureAwait(false);
                    return;
                }

                var expiry = CredentialExpiry.Cap(
                    validateNow,
                    outcome.Expiry,
                    options.MaximumCredentialLifetime
                );
                var afterTimestamp = options.TimeProvider.GetTimestamp();
                var afterNow = options.TimeProvider.GetUtcNow();
                var left = LifetimeLeft(
                    expiry,
                    afterNow,
                    acceptedTimestamp,
                    afterTimestamp,
                    options.MaximumCredentialLifetime,
                    options.TimeProvider
                );
                if (left < TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond))
                {
                    await WriteUnauthenticatedAsync(context, origin).ConfigureAwait(false);
                    return;
                }

                if (
                    !activeCall.TryActivate(
                        outcome.Principal,
                        afterTimestamp,
                        left + options.ExpiryGrace,
                        options.TimeProvider
                    )
                )
                {
                    await WriteAuthEndedPreStartAsync(
                            context,
                            SessionCodecKind.Json,
                            options.TerminalWriteDeadline,
                            options.TimeProvider,
                            requestAborted
                        )
                        .ConfigureAwait(false);
                    return;
                }

                principal = outcome.Principal;
                context.Response.Headers.CacheControl = "no-store";
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    requestAborted,
                    activeCall.Token
                );
                cancellation = linkedCts.Token;
            }

            // 5. Media types (OT-SES-810, 811).
            if (
                !TryNegotiate(
                    context,
                    operation,
                    out var requestCodec,
                    out responseCodec,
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
            catch
            {
                if (IsAuthEnded(activeCall, requestAborted))
                {
                    await WriteAuthEndedPreStartAsync(
                            context,
                            responseCodec,
                            options.TerminalWriteDeadline,
                            options.TimeProvider,
                            requestAborted
                        )
                        .ConfigureAwait(false);
                    return;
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

            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        responseCodec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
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
            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        responseCodec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            }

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
                catch
                {
                    if (IsAuthEnded(activeCall, requestAborted))
                    {
                        await WriteAuthEndedPreStartAsync(
                                context,
                                responseCodec,
                                options.TerminalWriteDeadline,
                                options.TimeProvider,
                                requestAborted
                            )
                            .ConfigureAwait(false);
                        return;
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

                if (IsAuthEnded(activeCall, requestAborted))
                {
                    await WriteAuthEndedPreStartAsync(
                            context,
                            responseCodec,
                            options.TerminalWriteDeadline,
                            options.TimeProvider,
                            requestAborted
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
            IAsyncEnumerable<ReadOnlyMemory<byte>> requestFrames =
                RestInvocation.EmptyRequestFrames;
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
                        if (IsAuthEnded(activeCall, requestAborted))
                        {
                            await WriteAuthEndedPreStartAsync(
                                    context,
                                    responseCodec,
                                    options.TerminalWriteDeadline,
                                    options.TimeProvider,
                                    requestAborted
                                )
                                .ConfigureAwait(false);
                            return;
                        }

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

            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        responseCodec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            }

            // 9. Validation & handler (OT-SES-315, 820, 831, 840).
            var callContext = new CallContext(
                operation.Descriptor.Key,
                principal,
                CallTransportKind.Rest,
                responseCodec,
                context.Connection.RemoteIpAddress
            );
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
                var invokeTask = operation.Invoke(invocation, cancellation);
                if (!invokeTask.IsCompleted)
                {
                    var asTask = invokeTask.AsTask();
                    if (activeCall is not null)
                    {
                        try
                        {
                            await asTask.WaitAsync(activeCall.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                            when (IsAuthEnded(activeCall, requestAborted))
                        {
                            _ = ObserveFaultAsync(asTask);
                            throw;
                        }
                    }
                    else
                    {
                        await asTask.ConfigureAwait(false);
                    }
                }
                else
                {
                    await invokeTask.ConfigureAwait(false);
                }
            }
            catch when (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        responseCodec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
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
                        FilterHandlerProblem(operation.Descriptor, ex.Problem)
                    );
                }
            }
            catch
            {
                if (invocation.Completion == RestCompletion.None)
                {
                    invocation.CompleteProblem(ProblemCodes.InternalError);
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

            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        responseCodec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (streamState.Fault is { } fault)
            {
                await WriteProblemAsync(
                        context,
                        fault,
                        responseCodec,
                        principal is not null,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }

            await WriteInvocationAsync(
                    context,
                    operation.Descriptor,
                    invocation,
                    responseCodec,
                    principal is not null,
                    activeCall,
                    options,
                    cancellation,
                    requestAborted
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsAuthEnded(activeCall, requestAborted))
        {
            await WriteAuthEndedPreStartAsync(
                    context,
                    responseCodec,
                    options.TerminalWriteDeadline,
                    options.TimeProvider,
                    requestAborted
                )
                .ConfigureAwait(false);
        }
        finally
        {
            linkedCts?.Dispose();
            activeCall?.Dispose();
        }
    }

    private static bool IsAuthEnded(RestActiveCall? activeCall, CancellationToken requestAborted) =>
        activeCall is { IsAuthEnded: true } && !requestAborted.IsCancellationRequested;

    private static TimeSpan LifetimeLeft(
        DateTimeOffset expiry,
        DateTimeOffset now,
        long acceptedTimestamp,
        long afterTimestamp,
        TimeSpan maximumLifetime,
        TimeProvider timeProvider
    )
    {
        var byExpiry = expiry - now;
        var byCap =
            maximumLifetime - timeProvider.GetElapsedTime(acceptedTimestamp, afterTimestamp);
        return byCap < byExpiry ? byCap : byExpiry;
    }

    private static async Task WriteInvocationAsync(
        HttpContext context,
        OperationDescriptor descriptor,
        RestInvocation invocation,
        SessionCodecKind codec,
        bool authenticated,
        RestActiveCall? activeCall,
        RestHostOptions options,
        CancellationToken cancellation,
        CancellationToken requestAborted
    )
    {
        if (IsAuthEnded(activeCall, requestAborted))
        {
            await WriteAuthEndedPreStartAsync(
                    context,
                    codec,
                    options.TerminalWriteDeadline,
                    options.TimeProvider,
                    requestAborted
                )
                .ConfigureAwait(false);
            return;
        }

        switch (invocation.Completion)
        {
            case RestCompletion.Problem:
                await WriteProblemAsync(
                        context,
                        FilterHandlerProblem(descriptor, invocation.Problem!),
                        codec,
                        authenticated,
                        allow: null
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

                try
                {
                    await context
                        .Response.Body.WriteAsync(invocation.UnaryPayload, cancellation)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (IsAuthEnded(activeCall, requestAborted))
                {
                    if (context.Response.HasStarted)
                    {
                        context.Abort();
                        return;
                    }

                    await WriteAuthEndedPreStartAsync(
                            context,
                            codec,
                            options.TerminalWriteDeadline,
                            options.TimeProvider,
                            requestAborted
                        )
                        .ConfigureAwait(false);
                }

                return;
            case RestCompletion.ServerStream:
                if (descriptor.Shape == CallShape.ClientStream)
                {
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
                        invocation.ServerStream!,
                        codec,
                        authenticated,
                        activeCall,
                        options,
                        cancellation,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            default:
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
        IAsyncEnumerable<ReadOnlyMemory<byte>> items,
        SessionCodecKind codec,
        bool authenticated,
        RestActiveCall? activeCall,
        RestHostOptions options,
        CancellationToken cancellation,
        CancellationToken requestAborted
    )
    {
        var enumerator = items.GetAsyncEnumerator(cancellation);
        Task<bool>? pendingMoveNext = null;
        try
        {
            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        codec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            }

            bool hasFirst;
            try
            {
                hasFirst = await MoveNextWithAuthAsync(
                        enumerator,
                        activeCall,
                        t => pendingMoveNext = t
                    )
                    .ConfigureAwait(false);
            }
            catch when (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        codec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ProblemException ex)
            {
                await WriteProblemAsync(
                        context,
                        ex.Problem.OrInternalError(),
                        codec,
                        authenticated,
                        allow: null
                    )
                    .ConfigureAwait(false);
                return;
            }
            catch
            {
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

            if (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteAuthEndedPreStartAsync(
                        context,
                        codec,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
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
            var writingFrame = false;
            try
            {
                if (hasFirst)
                {
                    if (IsAuthEnded(activeCall, requestAborted))
                    {
                        await WriteBoundedProblemFrameAsync(
                                context,
                                codec,
                                ProblemCodes.Unauthenticated,
                                options.TerminalWriteDeadline,
                                options.TimeProvider,
                                requestAborted
                            )
                            .ConfigureAwait(false);
                        return;
                    }

                    writingFrame = true;
                    if (
                        !await WriteMessageFrameAsync(
                                context,
                                output,
                                enumerator.Current,
                                cancellation
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return;
                    }

                    writingFrame = false;
                }

                while (
                    await MoveNextWithAuthAsync(enumerator, activeCall, t => pendingMoveNext = t)
                        .ConfigureAwait(false)
                )
                {
                    if (IsAuthEnded(activeCall, requestAborted))
                    {
                        await WriteBoundedProblemFrameAsync(
                                context,
                                codec,
                                ProblemCodes.Unauthenticated,
                                options.TerminalWriteDeadline,
                                options.TimeProvider,
                                requestAborted
                            )
                            .ConfigureAwait(false);
                        return;
                    }

                    writingFrame = true;
                    if (
                        !await WriteMessageFrameAsync(
                                context,
                                output,
                                enumerator.Current,
                                cancellation
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        return;
                    }

                    writingFrame = false;
                }

                if (IsAuthEnded(activeCall, requestAborted))
                {
                    await WriteBoundedProblemFrameAsync(
                            context,
                            codec,
                            ProblemCodes.Unauthenticated,
                            options.TerminalWriteDeadline,
                            options.TimeProvider,
                            requestAborted
                        )
                        .ConfigureAwait(false);
                    return;
                }

                output.Clear();
                FrameCodec.Write(output, SessionFrame.End);
                writingFrame = true;
                await context
                    .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
                    .ConfigureAwait(false);
                writingFrame = false;
            }
            catch when (writingFrame)
            {
                context.Abort();
            }
            catch when (IsAuthEnded(activeCall, requestAborted))
            {
                await WriteBoundedProblemFrameAsync(
                        context,
                        codec,
                        ProblemCodes.Unauthenticated,
                        options.TerminalWriteDeadline,
                        options.TimeProvider,
                        requestAborted
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ProblemException ex)
            {
                await WriteProblemFrameAsync(
                        context,
                        codec,
                        ex.Problem.OrInternalError(),
                        requestAborted
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                await WriteProblemFrameAsync(
                        context,
                        codec,
                        ProblemCodes.InternalError,
                        requestAborted
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (pendingMoveNext is null || pendingMoveNext.IsCompleted)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _ = DisposeEnumeratorAfterPendingAsync(enumerator, pendingMoveNext);
            }
        }
    }

    private static async ValueTask<bool> MoveNextWithAuthAsync(
        IAsyncEnumerator<ReadOnlyMemory<byte>> enumerator,
        RestActiveCall? activeCall,
        Action<Task<bool>?> setPending
    )
    {
        var moveNext = enumerator.MoveNextAsync();
        if (moveNext.IsCompleted)
        {
            return await moveNext.ConfigureAwait(false);
        }

        if (activeCall is null)
        {
            return await moveNext.ConfigureAwait(false);
        }

        var task = moveNext.AsTask();
        setPending(task);
        var result = await task.WaitAsync(activeCall.Token).ConfigureAwait(false);
        setPending(null);
        return result;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Detached task faults after auth termination must be observed so they cannot become unobserved task exceptions."
    )]
    private static async Task ObserveFaultAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Observed after auth termination already ended the HTTP response.
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Deferred enumerator disposal waits for an in-flight MoveNextAsync to finish after auth termination and observes any failure."
    )]
    private static async Task DisposeEnumeratorAfterPendingAsync(
        IAsyncEnumerator<ReadOnlyMemory<byte>> enumerator,
        Task<bool> pending
    )
    {
        try
        {
            _ = await pending.ConfigureAwait(false);
        }
        catch
        {
            // Observed so the deferred disposal always runs without faulting the thread pool.
        }

        try
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Observed after auth termination already ended the HTTP response.
        }
    }

    private static async Task<bool> WriteMessageFrameAsync(
        HttpContext context,
        ArrayBufferWriter<byte> output,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellation
    )
    {
        output.Clear();
        FrameCodec.Write(output, new SessionFrame(FrameType.Message, payload));
        await context
            .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
            .ConfigureAwait(false);
        return true;
    }

    private static async Task WriteProblemFrameAsync(
        HttpContext context,
        SessionCodecKind codec,
        Problem problem,
        CancellationToken cancellation
    )
    {
        var payload = EncodeProblemOrInternal(codec, problem);
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(output, new SessionFrame(FrameType.Problem, payload));
        await context
            .Response.Body.WriteAsync(output.WrittenMemory, cancellation)
            .ConfigureAwait(false);
    }

    private static IOpenTransportRateLimiter? ResolveRateLimiter(
        RestHostOptions options,
        IServiceProvider? services
    ) =>
        options.RateLimiter
        ?? services?.GetService(typeof(IOpenTransportRateLimiter)) as IOpenTransportRateLimiter;

    private static Problem FilterHandlerProblem(OperationDescriptor descriptor, Problem problem)
    {
        problem = problem.OrInternalError();
        if (!problem.HasAllowedStatus)
        {
            return ProblemCodes.InternalError;
        }

        // Protocol table problems the runtime and generator emit (OT-SES-400) are not catalog-gated;
        // handler problems with a peer type must list their status on the operation (OT-SES-411).
        if (IsProtocolTableProblem(problem))
        {
            return problem;
        }

        foreach (var allowed in descriptor.Problems)
        {
            if (allowed == problem.Status)
            {
                return problem;
            }
        }

        return ProblemCodes.InternalError;
    }

    private static bool IsProtocolTableProblem(Problem problem) =>
        problem.Type.StartsWith(ProblemCodes.TypePrefix, StringComparison.Ordinal)
        && string.Equals(
            problem.Title,
            problem.Type[ProblemCodes.TypePrefix.Length..],
            StringComparison.Ordinal
        );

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

    private static void AttachCors(HttpContext context, string origin)
    {
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlExposeHeaders = "Allow, WWW-Authenticate";
        context.Response.Headers.Append("Vary", "Origin");
    }

    private static Task WriteUnauthenticatedAsync(HttpContext context, string? origin)
    {
        _ = origin;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return WriteProblemAsync(
            context,
            ProblemCodes.Unauthenticated,
            SessionCodecKind.Json,
            authenticated: false,
            allow: null
        );
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A stalled or failing auth-termination write must abort the HTTP connection so the caller cannot outlive expiry or revocation."
    )]
    private static async Task WriteAuthEndedPreStartAsync(
        HttpContext context,
        SessionCodecKind codec,
        TimeSpan deadline,
        TimeProvider timeProvider,
        CancellationToken requestAborted
    )
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        using var deadlineCts = new CancellationTokenSource(deadline, timeProvider);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted,
            deadlineCts.Token
        );
        try
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Unauthenticated,
                    codec,
                    authenticated: true,
                    allow: null,
                    cancellation: writeCts.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            context.Abort();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A stalled or failing terminal PROBLEM frame write must abort the HTTP connection so the caller cannot outlive expiry or revocation."
    )]
    private static async Task WriteBoundedProblemFrameAsync(
        HttpContext context,
        SessionCodecKind codec,
        Problem problem,
        TimeSpan deadline,
        TimeProvider timeProvider,
        CancellationToken requestAborted
    )
    {
        using var deadlineCts = new CancellationTokenSource(deadline, timeProvider);
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted,
            deadlineCts.Token
        );
        try
        {
            await WriteProblemFrameAsync(context, codec, problem, writeCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            context.Abort();
        }
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        Problem problem,
        SessionCodecKind codec,
        bool authenticated,
        string? allow,
        bool statusAlreadySet = false,
        CancellationToken cancellation = default
    )
    {
        problem = problem.OrInternalError();
        var payload = EncodeProblemOrInternal(codec, problem);
        if (!statusAlreadySet)
        {
            context.Response.StatusCode = problem.Status;
        }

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

        await context.Response.Body.WriteAsync(payload, cancellation).ConfigureAwait(false);
    }

    private static byte[] EncodeProblemOrInternal(SessionCodecKind codec, Problem problem)
    {
        problem = problem.OrInternalError();
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteProblem(codec, writer, problem);
        if (reason != WireReason.None || writer.WrittenCount > SessionLimits.ProblemPayload)
        {
            writer.Clear();
            _ = ProtocolCodec.WriteProblem(codec, writer, ProblemCodes.InternalError);
        }

        return writer.WrittenMemory.ToArray();
    }

    private static string UnaryMedia(SessionCodecKind codec) =>
        codec == SessionCodecKind.MessagePack ? MessagePack : Json;

    private static string FramesMedia(SessionCodecKind codec) =>
        codec == SessionCodecKind.MessagePack ? MessagePackFrames : JsonFrames;
}
