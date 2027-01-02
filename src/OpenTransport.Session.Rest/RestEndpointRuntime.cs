using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;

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

    /// <summary>
    /// Runs the pipeline for one mapped REST operation (or a 405 <c>not-allowed</c> route). A request that carries a
    /// token is tracked by <paramref name="host"/> and ends on its expiry or revocation (OT-SES-824).
    /// </summary>
    public static Task HandleAsync(HttpContext context, RestOperation operation, RestHost host)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(host);
        return HandleAsync(context, operation, host, builder: null);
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
        List<RestHostOptions> own,
        ResponseDeadline? response = null
    ) =>
        WriteRefusalAsync(
            context,
            selection.Known ? ProblemCodes.NotAllowed : ProblemCodes.UnknownOperation,
            selection.Owners
                ?? [.. (builder?.ServicesOn(context.Request) ?? own).Union(selection.Offered)],
            selection.Allow,
            selection.IsFileDownload,
            response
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
    private static async Task WriteRefusalAsync(
        HttpContext context,
        Problem problem,
        List<RestHostOptions> hosts,
        string? allow,
        bool isFileDownload = false,
        ResponseDeadline? response = null
    )
    {
        if (isFileDownload)
        {
            context.Response.Headers.CacheControl = FileTransferHeaders.CacheControl;
            context.Response.Headers["Referrer-Policy"] = FileTransferHeaders.ReferrerPolicy;
        }

        if (!RestRoute.IsPreflight(context.Request))
        {
            _ = await ApplyOriginAsync(context, hosts, isFileDownload).ConfigureAwait(false);
        }

        await WriteProblemAsync(
                context,
                problem,
                SessionCodecKind.Json,
                call: null,
                allow,
                response: response
            )
            .ConfigureAwait(false);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410 maps any throw from the validator or the handler to 500 internal-error; the exception text is not a wire value."
    )]
    internal static async Task HandleAsync(
        HttpContext context,
        RestOperation operation,
        RestHost host,
        RestBuilderRoutes? builder,
        RestHostOptions? effectiveOptions = null
    )
    {
        var options = effectiveOptions ?? host.Options;
        var effectiveMessageLimit = options.GetMessageLimit(operation.Descriptor.Key);
        var effectiveClientStreamLimit = options.GetClientStreamLimit(operation.Descriptor.Key);
        var effectiveTimeout = options.GetRequestTimeout(
            operation.Descriptor.Key,
            operation.Descriptor.Shape
        );
        if (
            operation.Descriptor.Shape is CallShape.FileDownload or CallShape.FileUpload
            && effectiveMessageLimit < SessionLimits.FileMessageLimitFloorBytes
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(host),
                $"MessageLimit must be at least {SessionLimits.FileMessageLimitFloorBytes} for file operations (OT-SES-328)."
            );
        }

        var isFileDownload = operation.Descriptor.Shape == CallShape.FileDownload;
        var requestAborted = context.RequestAborted;
        using var timeoutCts =
            effectiveTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan
                ? new CancellationTokenSource(timeout, options.TimeProvider)
                : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted, timeoutCts.Token)
            : null;
        var cancellation = linkedCts?.Token ?? requestAborted;
        // Post-expiry 503 PROBLEM writes use TerminalWriteDeadline (OT-SES-825 / OT-SES-824), not RequestTimeout.
        var response = new ResponseDeadline(
            context,
            operation.Descriptor.Key,
            timeoutCts,
            host.TerminalWriteDeadline,
            options.TimeProvider
        );
        // Cap the body to the operation ceiling (+1) when the host left Kestrel at 30 MiB.
        var maxBody = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBody is { IsReadOnly: false })
        {
            maxBody.MaxRequestBodySize = operation.Descriptor.Shape switch
            {
                CallShape.ClientStream => effectiveClientStreamLimit + 1L,
                CallShape.FileUpload => null,
                _ => effectiveMessageLimit + 1L,
            };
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
            await RefuseAsync(context, selection, builder, [options], response)
                .ConfigureAwait(false);
            return;
        }

        // OT-SES-834: every response of a file-download route, preflights, problems and anonymous
        // answers included, carries Cache-Control: no-store and Referrer-Policy: no-referrer.
        if (isFileDownload)
        {
            context.Response.Headers.CacheControl = FileTransferHeaders.CacheControl;
            context.Response.Headers["Referrer-Policy"] = FileTransferHeaders.ReferrerPolicy;
        }

        if (RestRoute.IsPreflight(context.Request))
        {
            await WritePreflightAsync(
                    context,
                    operation.Method,
                    options.CorsPolicyName,
                    isFileDownload,
                    operation.IsRawFileUpload
                )
                .ConfigureAwait(false);
            return;
        }

        // From here the response depends on Origin, and an allowed one can read it, a refusal too.
        var originAllowed = await ApplyOriginAsync(context, [options], isFileDownload)
            .ConfigureAwait(false);

        // 2. Query (OT-SES-802). Decoded keys so access%5Ftoken is token-in-url.
        if (context.Request.QueryString.HasValue)
        {
            await WriteProblemAsync(
                    context,
                    context.Request.Query.ContainsKey("access_token")
                        ? ProblemCodes.TokenInUrl
                        : ProblemCodes.QueryNotAllowed,
                    SessionCodecKind.Json,
                    call: null,
                    allow: null,
                    response: response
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
                    call: null,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        // 4. Credentials (OT-SES-830).
        var roles = operation.Descriptor.Roles;
        if (!TryReadBearer(context, out var token, out var bearerPresent))
        {
            await WriteUnauthenticatedAsync(context, response: response).ConfigureAwait(false);
            return;
        }

        if (!bearerPresent)
        {
            if (roles is not null)
            {
                await WriteUnauthenticatedAsync(context, response: response).ConfigureAwait(false);
                return;
            }

            try
            {
                await RunCallAsync(
                        context,
                        operation,
                        host,
                        invoke,
                        rawParameters!,
                        principal: null,
                        call: null,
                        response,
                        effectiveMessageLimit,
                        effectiveClientStreamLimit,
                        cancellation
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (response.IsTimedOut && !context.Response.HasStarted)
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.Unavailable,
                        SessionCodecKind.Json,
                        call: null,
                        allow: null,
                        response: response
                    )
                    .ConfigureAwait(false);
            }
            return;
        }

        // Every answer to a request that carried a token is no-store (OT-SES-824, 833), the successful ones too.
        context.Response.Headers.CacheControl = "no-store";

        // Tracked from before the validation, so that a revocation that overlaps it refuses the call.
        using var call = new RestCall(
            host,
            GetLogger(context),
            operation.Descriptor.Key,
            cancellation
        );
        host.Track(call);
        // Taken here, not on the thread that validates: the lifetime counts from the moment the request was accepted.
        var acceptedAt = options.TimeProvider.GetUtcNow();
        try
        {
            await SuperviseAsync(
                    context,
                    call,
                    () =>
                        AuthenticateAndRunAsync(
                            context,
                            operation,
                            host,
                            invoke,
                            rawParameters!,
                            token!,
                            acceptedAt,
                            call,
                            response,
                            effectiveMessageLimit,
                            effectiveClientStreamLimit
                        )
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (response.IsTimedOut && !context.Response.HasStarted)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Unavailable,
                    SessionCodecKind.Json,
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
        }
    }

    // OT-SES-803 step 4 for a request that carried a token, then the rest of the pipeline. A disposal that overlaps
    // the validation ends the call like any other.
    private static async Task AuthenticateAndRunAsync(
        HttpContext context,
        RestOperation operation,
        RestHost host,
        RestInvoke invoke,
        string[] rawParameters,
        string token,
        DateTimeOffset acceptedAt,
        RestCall call,
        ResponseDeadline response,
        int effectiveMessageLimit,
        long effectiveClientStreamLimit
    )
    {
        var recoveryGeneration = host.CaptureRecoveryGeneration();
        if (
            await ValidateCredentialAsync(context, host, token, acceptedAt, call, response)
                .ConfigureAwait(false)
            is not { } outcome
        )
        {
            return;
        }

        if (
            !outcome.Accepted
            || outcome.Principal is not { } principal
            || !host.TryAccept(
                call,
                principal,
                CredentialExpiry.Cap(acceptedAt, outcome.Expiry, host.MaximumCredentialLifetime)
            )
        )
        {
            await WriteUnauthenticatedAsync(context, call, response).ConfigureAwait(false);
            return;
        }

        host.NotifyAuthRaceIfNeeded(recoveryGeneration);

        await RunCallAsync(
                context,
                operation,
                host,
                invoke,
                rawParameters,
                principal,
                call,
                response,
                effectiveMessageLimit,
                effectiveClientStreamLimit,
                call.Token
            )
            .ConfigureAwait(false);
    }

    // OT-SES-824. Runs an authenticated call, and ends it when its credential does, or when its validation gave no
    // result (OT-SES-835): the handler is cancelled, waited for
    // until the deadline, and only then is the 401 or the PROBLEM written, so never beside a write of the handler. The
    // request, and with it the services of the handler, lasts until the handler has returned.
    private static async Task SuperviseAsync(HttpContext context, RestCall call, Func<Task> run)
    {
        // On its own task: a handler that blocks its thread is still abandoned at the deadline.
        var running = Task.Run(run, CancellationToken.None);
        await Task.WhenAny(running, call.Ended).ConfigureAwait(false);
        if (!call.Ended.IsCompleted)
        {
            await running.ConfigureAwait(false);
            return;
        }

        // A MESSAGE the transport has not taken cannot be followed by anything.
        var aborted = call.IsWritingMessage;
        if (aborted)
        {
            context.Abort();
        }

        var deadline = call.Deadline;
        var returned = await Task.WhenAny(running, deadline).ConfigureAwait(false) == running;
        using var finished = new CancellationTokenSource();
        Task? taken = null;
        if (returned)
        {
            await ObserveEndedAsync(running, call.Logger, call.OperationKey, call.Token)
                .ConfigureAwait(false);
            if (!aborted && call.HasUnfinishedWrite)
            {
                context.Abort();
            }
            else if (!aborted)
            {
                if (!call.IsResponseOver)
                {
                    await EndResponseAsync(context, call, deadline).ConfigureAwait(false);
                }

                taken = deadline;
            }
        }
        else if (call.StatusSent)
        {
            context.Abort();
        }
        else
        {
            // The 401 has one further deadline of its own.
            taken = Task.Delay(
                call.Host.TerminalWriteDeadline,
                call.Host.Options.TimeProvider,
                finished.Token
            );
            await EndResponseAsync(context, call, taken).ConfigureAwait(false);
        }

        // Kestrel does not tell when the client has taken a response: it can still hold all of it behind a
        // flow-control window or a full socket. Past the deadline it is aborted. On HTTP/2 that can be a RST_STREAM
        // for a stream the client already saw closed, which RFC 9113 section 5.1 lets it treat as a connection error.
        if (taken is not null && EndsResponseOnCompletion(context))
        {
            await taken.ConfigureAwait(false);
            context.Abort();
        }

        await finished.CancelAsync().ConfigureAwait(false);
        call.MarkAnswered();
        if (!returned)
        {
            await ObserveEndedAsync(running, call.Logger, call.OperationKey, call.Token)
                .ConfigureAwait(false);
        }
    }

    // OT-SES-835. The validator's result, or null when there is none to judge: the call has then ended, with 500 or as
    // it was already ending. An abort of the request throws. A validator without a result, or left behind, has its
    // token cancelled.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any throw from the validator is 500 internal-error; the exception text is not a wire or log value."
    )]
    private static async Task<CredentialValidation?> ValidateCredentialAsync(
        HttpContext context,
        RestHost host,
        string token,
        DateTimeOffset acceptedAt,
        RestCall call,
        ResponseDeadline response
    )
    {
        var options = host.Options;
        var client = context.RequestAborted;
        var validatorToken = call.ValidationToken;
        var (validating, returned) = await StartValidatorAsync(
                () => options.Validator.ValidateAsync(token, acceptedAt, validatorToken).AsTask(),
                CredentialBounds.TimerWait(host.CredentialValidationDeadline),
                options.TimeProvider,
                client
            )
            .ConfigureAwait(false);
        if (!returned || client.IsCancellationRequested)
        {
            call.CancelValidation();
            _ = ObserveAbandonedAsync(validating, call.Logger, call.OperationKey);
            // RequestTimeout cancels RestCall (and ValidationToken) while the client is still connected:
            // rethrow so HandleAsync answers 503 unavailable, not 500 from Fail().
            if (response.IsTimedOut && !client.IsCancellationRequested)
            {
                throw new OperationCanceledException(validatorToken);
            }

            if (!client.IsCancellationRequested)
            {
                LogValidationFailed(call.Logger, call.OperationKey, typeof(TimeoutException));
                call.Fail();
            }
            else if (!call.IsEnding)
            {
                // Not only a client that left: a request timeout cancels this token with the client still there, and
                // only the cancellation makes its middleware answer. Returning would answer an empty 200.
                client.ThrowIfCancellationRequested();
            }

            return null;
        }

        try
        {
            // The interface forbids null, but only to a compiler: it is a validation without a result, like a throw.
            var outcome =
                await validating.ConfigureAwait(false)
                ?? throw new InvalidOperationException("The validator returned no result.");
            call.ValidationReturned();
            return outcome;
        }
        catch (OperationCanceledException)
            when (response.IsTimedOut && !client.IsCancellationRequested)
        {
            call.CancelValidation();
            throw;
        }
        catch (Exception ex)
        {
            call.CancelValidation();
            // The cancellation of a call that is already ending is no failure of the validator.
            if (ex is not OperationCanceledException || !call.IsEnding)
            {
                LogValidationFailed(call.Logger, call.OperationKey, ex.GetType());
            }

            call.Fail();
            return null;
        }
    }

    // The validator's task, and whether it completed before both the deadline and an abort of the client.
    private static async Task<(
        Task<CredentialValidation> Validating,
        bool Returned
    )> StartValidatorAsync(
        Func<Task<CredentialValidation>> validate,
        TimeSpan deadline,
        TimeProvider clock,
        CancellationToken client
    )
    {
        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(client);
        // Armed before the validator is called: the deadline counts from there.
        var limit = Task.Delay(deadline, clock, stopWaiting.Token);
        // On its own task: a validator that blocks its thread is still left at the deadline.
        var validating = Task.Run(validate, CancellationToken.None);
        var returned = await Task.WhenAny(validating, limit).ConfigureAwait(false) == validating;
        await stopWaiting.CancelAsync().ConfigureAwait(false);
        return (validating, returned);
    }

    // The type only: a validator's message can quote the token.
    private static void LogValidationFailed(ILogger? log, string operationKey, Type error)
    {
        if (log is { } logger)
        {
            RestLog.CredentialValidationFailed(logger, operationKey, error.FullName ?? error.Name);
        }
    }

    // A validator that was left behind: its result is discarded, a failure other than the cancellation is logged.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The request no longer waits for the validator; a later throw of it is logged."
    )]
    private static async Task ObserveAbandonedAsync(
        Task validating,
        ILogger? log,
        string operationKey
    )
    {
        try
        {
            await validating.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogValidationFailed(log, operationKey, ex.GetType());
        }
    }

    // What the handler of an ended call throws is no answer: the cancellation is expected, anything else is logged.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The call has its answer; a later throw of its handler is logged."
    )]
    private static async Task ObserveEndedAsync(
        Task running,
        ILogger? log,
        string operationKey,
        CancellationToken token
    )
    {
        try
        {
            await running.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (log is { } logger)
            {
                RestLog.UnhandledException(logger, operationKey, ex);
            }
        }
    }

    // The 401, 500 or 503 before a status, the terminal PROBLEM after the 200 of a server stream, aborted when not taken in time.
    private static async Task EndResponseAsync(HttpContext context, RestCall call, Task deadline)
    {
        var write = call.IsStream
            ? WriteLastAsync(context, ProblemFrame(call.Codec, call.EndProblem))
            : WriteEndedAsync(context, call.Codec, call.EndProblem);
        if (await Task.WhenAny(write, deadline).ConfigureAwait(false) != write)
        {
            context.Abort();
        }

        await AwaitAbortableAsync(context, call, write).ConfigureAwait(false);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed response write is logged and the response aborted."
    )]
    private static async Task AwaitAbortableAsync(HttpContext context, RestCall call, Task write)
    {
        try
        {
            await write.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (call.Logger is { } logger)
            {
                RestLog.ResponseWriteFailed(logger, call.OperationKey, ex);
            }

            context.Abort();
        }
    }

    private static Task WriteEndedAsync(
        HttpContext context,
        SessionCodecKind codec,
        Problem problem
    )
    {
        var encoded = ProblemCodes.EncodeOrInternal(codec, problem);
        if (encoded.Problem.Status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }

        CloseAfterResponse(context);
        SetProblemHead(context, encoded.Problem.Status, codec);
        // Stated, so the answer is whole for the client while the request still waits for its handler: a server
        // whose completion only flushes sends no end of its own.
        context.Response.ContentLength = encoded.Payload.Length;
        return WriteLastAsync(context, encoded.Payload);
    }

    // Completing the response keeps the write in flight until the server has handed all of it to the transport.
    private static async Task WriteLastAsync(HttpContext context, ReadOnlyMemory<byte> payload)
    {
        await context.Response.Body.WriteAsync(payload).ConfigureAwait(false);
        await context.Response.CompleteAsync().ConfigureAwait(false);
    }

    private static ReadOnlyMemory<byte> ProblemFrame(SessionCodecKind codec, Problem problem)
    {
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            output,
            new SessionFrame(
                FrameType.Problem,
                ProblemCodes.EncodeOrInternal(codec, problem).Payload
            )
        );
        return output.WrittenMemory;
    }

    // OT-SES-803 steps 5 to 9. For an authenticated call the token is cancelled when the call ends, and every write
    // passes the call's gate.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410 maps any throw from a component or the handler to 500 internal-error; the exception text is not a wire value."
    )]
    private static async Task RunCallAsync(
        HttpContext context,
        RestOperation operation,
        RestHost host,
        RestInvoke invoke,
        string[] rawParameters,
        SessionPrincipal? principal,
        RestCall? call,
        ResponseDeadline response,
        int effectiveMessageLimit,
        long effectiveClientStreamLimit,
        CancellationToken cancellation
    )
    {
        var options = host.Options;
        var maxBody = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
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
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        if (call is not null)
        {
            call.Codec = responseCodec;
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
                        call,
                        allow: null,
                        response: response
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
                        call,
                        allow: null,
                        response: response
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
        catch (Exception ex) when (call is not { IsEnding: true })
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.AuthorizationFailed(logger, operation.Descriptor.Key, ex);
            }

            await WriteProblemAsync(
                    context,
                    ProblemCodes.InternalError,
                    responseCodec,
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        // A component that returns after the call ended: nothing more of the request is read.
        call?.Token.ThrowIfCancellationRequested();
        if (!authorized)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Forbidden,
                    responseCodec,
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        // 8. Body (OT-SES-810, 812, 950).
        if (host.IsDisposed || options.IsDraining?.Invoke() == true)
        {
            await WriteProblemAsync(
                    context,
                    ProblemCodes.Unavailable,
                    responseCodec,
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        // 9. Optional per-call rate limit (OT-SES-803 step 9, OT-SES-317, point P140).
        var rateLimiter = ResolveRateLimiter(options, context.RequestServices);
        if (rateLimiter is not null)
        {
            cancellation.ThrowIfCancellationRequested();

            using var timeoutCts =
                options.RateLimitTimeout > TimeSpan.Zero
                && options.RateLimitTimeout <= MaxRateLimitTimerDelay
                    ? new CancellationTokenSource(options.RateLimitTimeout, options.TimeProvider)
                    : null;
            using var checkCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellation);

            var allowed = false;
            var timedOut = false;
            Exception? hookException = null;
            ValueTask<bool> pending;
            try
            {
                pending = rateLimiter.AllowAsync(
                    new CallRateLimitContext(
                        operation.Descriptor,
                        principal,
                        context.Connection.RemoteIpAddress,
                        CallTransportKind.Rest,
                        responseCodec
                    ),
                    checkCts.Token
                );
            }
            catch (Exception ex) when (call is not { IsEnding: true })
            {
                hookException = ex;
                pending = default;
            }

            if (hookException is null)
            {
                if (pending.IsCompleted)
                {
                    try
                    {
                        allowed = pending.GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        hookException = ex;
                    }
                }
                else
                {
                    var checkTask = pending.AsTask();
                    // winner: 0 = pending, 1 = check completed before timeout, 2 = timed out, 3 = request aborted.
                    // RunContinuationsAsynchronously ensures the call resumes outside cancellation callbacks so
                    // earlier hook registrations observe cancellation before the handler starts (OT-SES-317).
                    var winnerBox = new StrongBoxInt();
                    var gate = new TaskCompletionSource<int>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    using var abortReg = cancellation.Register(
                        static state =>
                        {
                            var (w, g) = ((StrongBoxInt, TaskCompletionSource<int>))state!;
                            if (Interlocked.CompareExchange(ref w.Value, 3, 0) == 0)
                            {
                                g.TrySetResult(3);
                            }
                        },
                        (winnerBox, gate)
                    );
                    using var timeoutReg = timeoutCts is not null
                        ? timeoutCts.Token.Register(
                            static state =>
                            {
                                var (w, g) = ((StrongBoxInt, TaskCompletionSource<int>))state!;
                                if (Interlocked.CompareExchange(ref w.Value, 2, 0) == 0)
                                {
                                    g.TrySetResult(2);
                                }
                            },
                            (winnerBox, gate)
                        )
                        : default;
                    _ = checkTask.ContinueWith(
                        static (completed, state) =>
                        {
                            _ = completed.Exception;
                            var (w, g, tCts) = ((
                                StrongBoxInt,
                                TaskCompletionSource<int>,
                                CancellationTokenSource?
                            ))
                                state!;
                            var outcome = tCts is { IsCancellationRequested: true } ? 2 : 1;
                            if (Interlocked.CompareExchange(ref w.Value, outcome, 0) == 0)
                            {
                                g.TrySetResult(outcome);
                            }
                        },
                        (winnerBox, gate, timeoutCts),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );

                    var outcome = await gate.Task.ConfigureAwait(false);
                    if (outcome == 3)
                    {
                        Observe(checkTask);
                        cancellation.ThrowIfCancellationRequested();
                    }

                    if (outcome == 2)
                    {
                        Observe(checkTask);
                        timedOut = true;
                    }
                    else
                    {
                        try
                        {
                            allowed = await checkTask.ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            hookException = ex;
                        }
                    }
                }
            }

            cancellation.ThrowIfCancellationRequested();

            if (timedOut)
            {
                if (GetLogger(context) is { } logger)
                {
                    RestLog.RateLimiterFailed(
                        logger,
                        operation.Descriptor.Key,
                        new TimeoutException("The per-call rate-limit check timed out.")
                    );
                }

                if (options.FailureModeDeny)
                {
                    await WriteProblemAsync(
                            context,
                            ProblemCodes.InternalError,
                            responseCodec,
                            call,
                            allow: null,
                            response: response
                        )
                        .ConfigureAwait(false);
                    return;
                }

                // failureModeDeny is false (default): fail-open on timeout.
                allowed = true;
            }
            else if (hookException is not null)
            {
                if (GetLogger(context) is { } logger)
                {
                    RestLog.RateLimiterFailed(logger, operation.Descriptor.Key, hookException);
                }

                if (options.FailureModeDeny)
                {
                    await WriteProblemAsync(
                            context,
                            ProblemCodes.InternalError,
                            responseCodec,
                            call,
                            allow: null,
                            response: response
                        )
                        .ConfigureAwait(false);
                    return;
                }

                // failureModeDeny is false (default): fail-open on hook exception.
                allowed = true;
            }

            if (!allowed)
            {
                cancellation.ThrowIfCancellationRequested();
                await WriteProblemAsync(
                        context,
                        ProblemCodes.TooManyCalls,
                        responseCodec,
                        call,
                        allow: null,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            cancellation.ThrowIfCancellationRequested();

            // OT-SES-803 step 9: if host drain started while the rate-limit check ran and the call is let through,
            // check drain again before step 10 (body reading) and answer 503 unavailable. A disposed host is the
            // same refusal: write 503 under the response token (RequestTimeout / TerminalWriteDeadline / RequestAborted).
            if (host.IsDisposed || options.IsDraining?.Invoke() == true)
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.Unavailable,
                        responseCodec,
                        call,
                        allow: null,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }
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

            if (operation.Descriptor.Shape == CallShape.FileUpload)
            {
                // The form and the parts are read by FileUploadBody (OT-SES-814 to 816); its errors reach the
                // generated loop, which answers them.
                requestFrames = FileUploadBody.Read(
                    context.Request,
                    effectiveMessageLimit,
                    cancellation
                );
            }
            else if (operation.Descriptor.Shape == CallShape.ClientStream)
            {
                if (
                    context.Request.ContentLength is > 0 and var length
                    && length > effectiveClientStreamLimit
                )
                {
                    await WriteProblemAsync(
                            context,
                            ProblemCodes.PayloadTooLarge,
                            responseCodec,
                            call,
                            allow: null,
                            response: response
                        )
                        .ConfigureAwait(false);
                    return;
                }

                requestFrames = ReadFramesAsync(
                    context,
                    effectiveMessageLimit,
                    effectiveClientStreamLimit,
                    streamState,
                    cancellation
                );
            }
            else
            {
                var body = await ReadBodyAsync(context, effectiveMessageLimit, cancellation)
                    .ConfigureAwait(false);
                if (body.Problem is not null)
                {
                    await WriteProblemAsync(
                            context,
                            body.Problem,
                            responseCodec,
                            call,
                            allow: null,
                            response: response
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
        catch (Exception ex) when (call is not { IsEnding: true })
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
                    call,
                    allow: null,
                    response: response
                )
                .ConfigureAwait(false);
            return;
        }

        call?.Token.ThrowIfCancellationRequested();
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
        catch (ProblemException ex) when (call is not { IsEnding: true })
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
        catch (Exception ex) when (call is not { IsEnding: true })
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

        // The handler's result is not used once the call ended.
        call?.Token.ThrowIfCancellationRequested();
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
                    call,
                    allow: null,
                    operationKey: operation.Descriptor.Key,
                    response: response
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
                call,
                response,
                call is null ? cancellation : context.RequestAborted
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
        RestCall? call,
        ResponseDeadline response,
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
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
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
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            case RestCompletion.Unary:
                // A handler that completed after RequestTimeout expired answers 503, not 200.
                cancellation.ThrowIfCancellationRequested();
                if (call is not null && !call.TryBeginWrite(RestWrite.Last, stream: false))
                {
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = UnaryMedia(codec);
                await WriteAsync(context, call, invocation.UnaryPayload, cancellation, response)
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
                            call,
                            allow: null,
                            response: response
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
                        call,
                        response,
                        cancellation
                    )
                    .ConfigureAwait(false);
                return;
            case RestCompletion.FileDownload:
                if (descriptor.Shape != CallShape.FileDownload || descriptor.File is null)
                {
                    if (GetLogger(context) is { } fileLogger)
                    {
                        RestLog.InvalidInvocationCompletion(
                            fileLogger,
                            descriptor.Key,
                            invocation.Completion
                        );
                    }

                    await WriteProblemAsync(
                            context,
                            ProblemCodes.InternalError,
                            codec,
                            call,
                            allow: null,
                            response: response
                        )
                        .ConfigureAwait(false);
                    return;
                }

                await WriteFileDownloadAsync(
                        context,
                        call,
                        descriptor,
                        invocation.FileDownload!,
                        codec,
                        response,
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
                        call,
                        allow: null,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
        }
    }

    // OT-SES-822, OT-SES-823 and OT-SES-834. The first chunk, or the end of the file, is read before the 200, so a first
    // chunk or a length that does not fit is a 500. The call's write gate is taken before the first byte and held until
    // the response is complete: an end of the call during the download aborts it at once (OT-SES-823). An end before the
    // status writes nothing, and the supervisor answers the call.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The chunk source is caller code and may throw any type: every such fault is logged and becomes the 500 problem before the status, or an abort after it (OT-SES-324, OT-SES-822); no narrower type list exists."
    )]
    private static async Task WriteFileDownloadAsync(
        HttpContext context,
        RestCall? call,
        OperationDescriptor descriptor,
        TransferFile result,
        SessionCodecKind codec,
        ResponseDeadline response,
        CancellationToken cancellation
    )
    {
        var contract = descriptor.File!;
        // The chunks end with the call, as the items of a server stream do; the writes end with the request. The file
        // is disposed on every path, a refused contract included (OT-SES-324).
        var handler = call?.Token ?? cancellation;
        IAsyncEnumerator<ReadOnlyMemory<byte>>? enumerator = null;
        try
        {
            long? declared;
            try
            {
                declared = result.Stream.CanSeek
                    ? result.Stream.Length - result.Stream.Position
                    : null;
            }
            catch (Exception ex)
            {
                if ((call?.Logger ?? GetLogger(context)) is { } logger)
                {
                    RestLog.ResponseWriteFailed(logger, descriptor.Key, ex);
                }

                if (call is { IsEnding: true })
                {
                    return;
                }

                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (
                !contract.AllowsMediaType(result.ContentType)
                || (result.FileName is { } name && !FileContract.IsValidFileName(name))
                || declared is < 0
                || declared is { } limit && limit > contract.MaxFileBytes
            )
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            enumerator = ReadFileChunks(result.Stream, default).GetAsyncEnumerator(handler);

            bool hasFirst;
            try
            {
                hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (handler.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if ((call?.Logger ?? GetLogger(context)) is { } logger)
                {
                    RestLog.ResponseWriteFailed(logger, descriptor.Key, ex);
                }

                // A failure while the call is ending is the call's answer, and nothing more is written.
                if (call is { IsEnding: true })
                {
                    return;
                }

                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (
                hasFirst
                    ? !FitsFileChunk(contract, declared, 0, enumerator.Current)
                    : declared is > 0
            )
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.InternalError,
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            // Past this point the status is sent: the response is the file, or it is aborted.
            if (call is not null && !call.TryBeginWrite(RestWrite.Message, stream: false))
            {
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = result.ContentType;
            if (declared is { } length)
            {
                context.Response.ContentLength = length;
            }

            context.Response.Headers.ContentDisposition =
                FileTransferHeaders.FormatContentDisposition(contract.Disposition, result.FileName);
            context.Response.Headers.XContentTypeOptions = FileTransferHeaders.ContentTypeOptions;
            if (call is not null)
            {
                CloseAfterResponse(context);
            }

            try
            {
                long written = 0;
                var more = hasFirst;
                while (more)
                {
                    if (response.IsTimedOut)
                    {
                        context.Abort();
                        call?.EndWrite(responseOver: true);
                        return;
                    }

                    var chunk = enumerator.Current;
                    if (!FitsFileChunk(contract, declared, written, chunk))
                    {
                        context.Abort();
                        call?.EndWrite(responseOver: true);
                        return;
                    }

                    await response.WriteAsync(chunk).ConfigureAwait(false);
                    written += chunk.Length;
                    more = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }

                if (declared is { } expected && written != expected)
                {
                    context.Abort();
                    call?.EndWrite(responseOver: true);
                    return;
                }

                await context.Response.CompleteAsync().ConfigureAwait(false);
                call?.EndWrite(responseOver: true);
            }
            catch (OperationCanceledException)
                when (cancellation.IsCancellationRequested || handler.IsCancellationRequested)
            {
                context.Abort();
                call?.EndWrite(responseOver: true);
            }
            catch (Exception ex)
            {
                AbortFailedWrite(context, descriptor, call, ex);
            }
        }
        finally
        {
            try
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await result.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // The bytes of a download's stream, one buffer reused: the writer reads each slice before it asks for the next.
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFileChunks(
        Stream source,
        [EnumeratorCancellation] CancellationToken cancellation
    )
    {
        var buffer = new byte[SessionFileStream.MaxChunkBytes(SessionLimits.MessagePayload)];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (read == 0)
            {
                yield break;
            }

            yield return buffer.AsMemory(0, read);
        }
    }

    // A chunk of the file that is not empty and that the contract's ceiling and the declared length still allow after
    // the bytes already taken.
    private static bool FitsFileChunk(
        FileContract contract,
        long? declared,
        long written,
        ReadOnlyMemory<byte> chunk
    ) =>
        !chunk.IsEmpty
        && chunk.Length <= contract.MaxFileBytes - written
        && (declared is not { } expected || chunk.Length <= expected - written);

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
        RestCall? call,
        ResponseDeadline response,
        CancellationToken cancellation
    )
    {
        // The handler's items run under the call's token, the writes under the request's.
        var handler = call?.Token ?? cancellation;
        IAsyncEnumerator<ReadOnlyMemory<byte>>? enumerator = null;
        try
        {
            bool hasFirst;
            try
            {
                enumerator = items.GetAsyncEnumerator(handler);
                hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (handler.IsCancellationRequested)
            {
                throw;
            }
            catch (ProblemException ex) when (call is not { IsEnding: true })
            {
                await WriteProblemAsync(
                        context,
                        ProblemCodes.FilterHandlerProblem(descriptor, ex.Problem),
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (call is not { IsEnding: true })
            {
                var mapped = await MapRestExceptionAsync(
                        context,
                        options,
                        descriptor,
                        callContext,
                        ex,
                        handler
                    )
                    .ConfigureAwait(false);
                await WriteProblemAsync(
                        context,
                        mapped,
                        codec,
                        call,
                        allow: null,
                        operationKey: descriptor.Key,
                        response: response
                    )
                    .ConfigureAwait(false);
                return;
            }

            var output = new ArrayBufferWriter<byte>();
            var hasItem = hasFirst;
            while (hasItem)
            {
                if (response.IsTimedOut)
                {
                    if (context.Response.HasStarted)
                    {
                        await WriteProblemFrameAsync(
                                context,
                                descriptor,
                                codec,
                                ProblemCodes.Unavailable,
                                call,
                                response
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteProblemAsync(
                                context,
                                ProblemCodes.Unavailable,
                                codec,
                                call,
                                allow: null,
                                operationKey: descriptor.Key,
                                response: response
                            )
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (call is not null && !call.TryBeginWrite(RestWrite.Message, stream: true))
                {
                    return;
                }

                SetStreamHead(context, codec, call);
                if (
                    !await WriteMessageFrameAsync(
                            context,
                            descriptor,
                            output,
                            enumerator.Current,
                            call,
                            response,
                            cancellation
                        )
                        .ConfigureAwait(false)
                )
                {
                    return;
                }

                try
                {
                    hasItem = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (handler.IsCancellationRequested)
                {
                    // RequestTimeout after the 200 must surface as one PROBLEM frame (503), not an
                    // aborted connection: RestCall.Token is linked to the timeout CTS.
                    if (response.IsTimedOut && context.Response.HasStarted)
                    {
                        await WriteProblemFrameAsync(
                                context,
                                descriptor,
                                codec,
                                ProblemCodes.Unavailable,
                                call,
                                response
                            )
                            .ConfigureAwait(false);
                        return;
                    }

                    throw;
                }
                catch (ProblemException ex) when (call is not { IsEnding: true })
                {
                    await WriteProblemFrameAsync(
                            context,
                            descriptor,
                            codec,
                            ProblemCodes.FilterHandlerProblem(descriptor, ex.Problem),
                            call,
                            response
                        )
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (call is not { IsEnding: true })
                {
                    var mapped = await MapRestExceptionAsync(
                            context,
                            options,
                            descriptor,
                            callContext,
                            ex,
                            handler
                        )
                        .ConfigureAwait(false);
                    await WriteProblemFrameAsync(context, descriptor, codec, mapped, call, response)
                        .ConfigureAwait(false);
                    return;
                }
            }

            if (response.IsTimedOut)
            {
                if (context.Response.HasStarted)
                {
                    await WriteProblemFrameAsync(
                            context,
                            descriptor,
                            codec,
                            ProblemCodes.Unavailable,
                            call,
                            response
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await WriteProblemAsync(
                            context,
                            ProblemCodes.Unavailable,
                            codec,
                            call,
                            allow: null,
                            operationKey: descriptor.Key,
                            response: response
                        )
                        .ConfigureAwait(false);
                }

                return;
            }

            if (call is not null && !call.TryBeginWrite(RestWrite.Last, stream: true))
            {
                return;
            }

            SetStreamHead(context, codec, call);
            try
            {
                output.Clear();
                FrameCodec.Write(output, SessionFrame.End);
                await WriteAsync(context, call, output.WrittenMemory, cancellation, response)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AbortFailedWrite(context, descriptor, call, ex);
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

    // The 200 of a server stream goes out with its first bytes.
    private static void SetStreamHead(HttpContext context, SessionCodecKind codec, RestCall? call)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = FramesMedia(codec);
        if (call is not null)
        {
            CloseAfterResponse(context);
        }
    }

    // Kestrel ends a response when it is completed, so an abort afterwards cuts only what the client has not taken.
    // A server that is not Kestrel (the test server among them) ends it when the request returns: an abort would cut a
    // response the client was never given the end of. Kestrel's requests of every HTTP version have this feature.
    private static bool EndsResponseOnCompletion(HttpContext context) =>
        context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is not null;

    // An ended call is aborted at its deadline, and on HTTP/1.1 that closes the connection: it is not offered for
    // another request. Whether a stream will end this way is not known when its head is written.
    private static void CloseAfterResponse(HttpContext context)
    {
        if (
            EndsResponseOnCompletion(context)
            && (
                HttpProtocol.IsHttp11(context.Request.Protocol)
                || HttpProtocol.IsHttp10(context.Request.Protocol)
            )
        )
        {
            context.Response.Headers.Connection = "close";
        }
    }

    // The last bytes of a response. For an authenticated call the write ends when the server has handed all of them to
    // the transport.
    private static async Task WriteAsync(
        HttpContext context,
        RestCall? call,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellation,
        ResponseDeadline? response = null,
        bool problem = false
    )
    {
        if (response is null)
        {
            await context.Response.Body.WriteAsync(payload, cancellation).ConfigureAwait(false);
        }
        else if (problem)
        {
            await response.WriteProblemAsync(payload).ConfigureAwait(false);
        }
        else
        {
            await response.WriteAsync(payload).ConfigureAwait(false);
        }

        if (call is not null)
        {
            await context.Response.CompleteAsync().ConfigureAwait(false);
            call.EndWrite(responseOver: true);
        }
    }

    private static void AbortFailedWrite(
        HttpContext context,
        OperationDescriptor descriptor,
        RestCall? call,
        Exception exception
    )
    {
        if ((call?.Logger ?? GetLogger(context)) is { } logger)
        {
            RestLog.ResponseWriteFailed(logger, descriptor.Key, exception);
        }

        context.Abort();
        call?.EndWrite(responseOver: true);
    }

    // The caller began the write at the call's gate. False when it failed and the response was aborted.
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
        RestCall? call,
        ResponseDeadline response,
        CancellationToken cancellation
    )
    {
        try
        {
            output.Clear();
            FrameCodec.Write(output, new SessionFrame(FrameType.Message, payload));
            await response.WriteAsync(output.WrittenMemory).ConfigureAwait(false);
            call?.EndWrite(responseOver: false);
            return true;
        }
        catch (OperationCanceledException)
            when (response.IsClientAbort || cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AbortFailedWrite(context, descriptor, call, ex);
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
        RestCall? call,
        ResponseDeadline response
    )
    {
        if (call is not null && !call.TryBeginWrite(RestWrite.Last, stream: true))
        {
            return;
        }

        var encoded = ProblemCodes.EncodeOrInternal(codec, problem);
        ReportDowngrade(context, descriptor.Key, problem, encoded.Problem);
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(output, new SessionFrame(FrameType.Problem, encoded.Payload));
        try
        {
            await WriteAsync(
                    context,
                    call,
                    output.WrittenMemory,
                    CancellationToken.None,
                    response,
                    problem: true
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (response.IsClientAbort)
        {
            throw;
        }
        catch (Exception ex)
        {
            AbortFailedWrite(context, descriptor, call, ex);
        }
    }

    private sealed class StrongBoxInt
    {
        public int Value;
    }

    private static readonly TimeSpan MaxRateLimitTimerDelay = TimeSpan.FromMilliseconds(
        uint.MaxValue - 1
    );

    private static void Observe(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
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
        )?.CreateLogger(RestLog.Category);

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
        // Taken before the mapper runs: the call may end, and its request be gone, while it does.
        var log = GetLogger(context);
        var services = context.RequestServices;
        ExceptionMappingOutcome outcome;
        try
        {
            outcome = await ExceptionMapping
                .MapWithOutcomeAsync(
                    () => ResolveExceptionMapper(options, services),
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
            if (log is { } aborted)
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
            if (log is { } logger)
            {
                RestLog.UnhandledException(logger, descriptor.Key, exception);
            }
        }
        else if (outcome.MapperException is not null)
        {
            if (log is { } logger)
            {
                RestLog.ExceptionMapperFailed(logger, descriptor.Key, outcome.MapperException);
                RestLog.UnhandledException(logger, descriptor.Key, exception);
            }
        }
        else if (outcome.ResultCollapsed)
        {
            if (log is { } logger)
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
        if (operation.Descriptor.Shape == CallShape.FileDownload)
        {
            if (!TryAcceptFileDownload(context, operation.Descriptor.File!, out problem))
            {
                return false;
            }
        }
        else
        {
            var responseRow = ResponseRow(operation.Descriptor.Shape);
            if (!TryAccept(context, responseRow, out responseCodec, out problem))
            {
                return false;
            }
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

        // A file-upload's form is read from its body (OT-SES-814): a raw file or multipart/form-data.
        if (operation.Descriptor.Shape == CallShape.FileUpload)
        {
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

    /// <summary>
    /// OT-SES-813: a <c>file-download</c> accepts a request whose <c>Accept</c> is absent, <c>*/*</c>, or a valid
    /// RFC 9110 section 12.5.1 media range list by which at least one declared media type is acceptable: the most
    /// specific matching range decides, <c>q=0</c> excludes it, and no other weight is read. Any malformed entry
    /// or a list accepting no declared media type is 400 <c>unsupported-media-type</c>.
    /// </summary>
    private static bool TryAcceptFileDownload(
        HttpContext context,
        FileContract contract,
        out Problem? problem
    )
    {
        problem = null;
        var values = context.Request.Headers.Accept;
        if (values.Count == 0)
        {
            return true;
        }

        var ranges = new List<AcceptRange>();
        foreach (var header in values)
        {
            if (header is null)
            {
                continue;
            }

            if (!ParseAcceptHeader(header, ranges))
            {
                problem = ProblemCodes.UnsupportedMediaType;
                return false;
            }
        }

        if (ranges.Count == 0)
        {
            return true;
        }

        foreach (var allowed in contract.MediaTypes)
        {
            var allowedSlash = allowed.IndexOf('/', StringComparison.Ordinal);
            if (allowedSlash <= 0)
            {
                continue;
            }

            var allowedType = allowed.AsSpan(0, allowedSlash);
            var allowedSubtype = allowed.AsSpan(allowedSlash + 1);
            var bestLevel = -1;
            var bestAccepted = false;

            foreach (var range in ranges)
            {
                // Declared FileContract media types carry no parameters, so a range with parameters
                // does not match them.
                if (range.HasParameters)
                {
                    continue;
                }

                int level;
                if (range.Type == "*")
                {
                    level = 0;
                }
                else if (
                    range.Subtype == "*"
                    && range.Type.AsSpan().Equals(allowedType, StringComparison.OrdinalIgnoreCase)
                )
                {
                    level = 1;
                }
                else if (
                    range.Type.AsSpan().Equals(allowedType, StringComparison.OrdinalIgnoreCase)
                    && range
                        .Subtype.AsSpan()
                        .Equals(allowedSubtype, StringComparison.OrdinalIgnoreCase)
                )
                {
                    level = 2;
                }
                else
                {
                    continue;
                }

                if (level > bestLevel)
                {
                    bestLevel = level;
                    bestAccepted = !range.Excluded;
                }
                else if (level == bestLevel && !range.Excluded)
                {
                    bestAccepted = true;
                }
            }

            if (bestLevel >= 0 && bestAccepted)
            {
                return true;
            }
        }

        problem = ProblemCodes.UnsupportedMediaType;
        return false;
    }

    private readonly record struct AcceptRange(
        string Type,
        string Subtype,
        bool HasParameters,
        bool Excluded
    );

    private static bool ParseAcceptHeader(string header, List<AcceptRange> ranges)
    {
        if (!SplitOutsideQuotes(header, ',', out var entries))
        {
            return false;
        }

        foreach (var rawRange in entries)
        {
            var range = rawRange.Trim(HttpWhitespace);
            if (range.Length == 0)
            {
                continue;
            }

            if (!SplitOutsideQuotes(range, ';', out var parts) || parts.Count == 0)
            {
                return false;
            }

            var media = parts[0].Trim(HttpWhitespace);
            var slash = media.IndexOf('/', StringComparison.Ordinal);
            if (
                slash <= 0
                || slash == media.Length - 1
                || media.AsSpan(slash + 1).IndexOf('/') >= 0
            )
            {
                return false;
            }

            var type = media[..slash];
            var subtype = media[(slash + 1)..];
            if (!IsHttpToken(type) || !IsHttpToken(subtype))
            {
                return false;
            }

            if (type == "*" && subtype != "*")
            {
                return false;
            }

            var hasParameters = false;
            var sawQ = false;
            var excluded = false;
            for (var i = 1; i < parts.Count; i++)
            {
                var param = parts[i].Trim(HttpWhitespace);
                if (param.Length == 0)
                {
                    return false;
                }

                var eq = param.IndexOf('=', StringComparison.Ordinal);
                if (!sawQ)
                {
                    if (eq <= 0)
                    {
                        return false;
                    }

                    var name = param[..eq];
                    var value = param[(eq + 1)..];
                    if (!IsHttpToken(name))
                    {
                        return false;
                    }

                    if (string.Equals(name, "q", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseQValue(value, out excluded))
                        {
                            return false;
                        }

                        sawQ = true;
                    }
                    else
                    {
                        if (!IsHttpToken(value) && !IsHttpQuotedString(value))
                        {
                            return false;
                        }

                        hasParameters = true;
                    }
                }
                else
                {
                    // RFC 9110 section 12.5.1 accept-ext: token [ "=" ( token / quoted-string ) ].
                    if (eq < 0)
                    {
                        if (!IsHttpToken(param))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        var name = param[..eq];
                        var value = param[(eq + 1)..];
                        if (
                            !IsHttpToken(name)
                            || string.Equals(name, "q", StringComparison.OrdinalIgnoreCase)
                            || (!IsHttpToken(value) && !IsHttpQuotedString(value))
                        )
                        {
                            return false;
                        }
                    }
                }
            }

            ranges.Add(new AcceptRange(type, subtype, hasParameters, excluded));
        }

        return true;
    }

    private static readonly char[] HttpWhitespace = [' ', '\t'];

    private static bool SplitOutsideQuotes(string text, char separator, out List<string> parts)
    {
        parts = [];
        var start = 0;
        var inQuotes = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (escaped)
                {
                    if (!IsQuotedPairChar(c))
                    {
                        return false;
                    }

                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else if (!IsQdTextChar(c))
                {
                    return false;
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == separator)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (inQuotes || escaped)
        {
            return false;
        }

        parts.Add(text[start..]);
        return true;
    }

    // RFC 9110 section 12.4.2: qvalue = ( "0" [ "." 0*3DIGIT ] ) / ( "1" [ "." 0*3("0") ] ).
    private static bool TryParseQValue(string value, out bool isZero)
    {
        isZero = false;
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] == '0')
        {
            isZero = true;
            if (value.Length == 1)
            {
                return true;
            }

            if (value[1] != '.' || value.Length > 5)
            {
                return false;
            }

            for (var i = 2; i < value.Length; i++)
            {
                var c = value[i];
                if (c is < '0' or > '9')
                {
                    return false;
                }

                if (c != '0')
                {
                    isZero = false;
                }
            }

            return true;
        }

        if (value[0] == '1')
        {
            if (value.Length == 1)
            {
                return true;
            }

            if (value[1] != '.' || value.Length > 5)
            {
                return false;
            }

            for (var i = 2; i < value.Length; i++)
            {
                if (value[i] != '0')
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private static bool IsHttpToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsHttpTChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHttpTChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
        || c
            is '!'
                or '#'
                or '$'
                or '%'
                or '&'
                or '\''
                or '*'
                or '+'
                or '-'
                or '.'
                or '^'
                or '_'
                or '`'
                or '|'
                or '~';

    private static bool IsHttpQuotedString(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return false;
        }

        var escaped = false;
        for (var i = 1; i < value.Length - 1; i++)
        {
            var c = value[i];
            if (escaped)
            {
                if (!IsQuotedPairChar(c))
                {
                    return false;
                }

                escaped = false;
            }
            else if (c == '\\')
            {
                escaped = true;
            }
            else if (!IsQdTextChar(c))
            {
                return false;
            }
        }

        return !escaped;
    }

    private static bool IsQdTextChar(char c) =>
        c
            is '\t'
                or ' '
                or '!'
                or (>= '#' and <= '[')
                or (>= ']' and <= '~')
                or (>= '\u0080' and <= '\u00ff');

    private static bool IsQuotedPairChar(char c) =>
        c is '\t' or ' ' or (>= '!' and <= '~') or (>= '\u0080' and <= '\u00ff');

    private static (string Json, string MessagePack) ResponseRow(CallShape shape) =>
        shape == CallShape.ServerStream ? (JsonFrames, MessagePackFrames) : (Json, MessagePack);

    private static (string Json, string MessagePack) RequestRow(CallShape shape) =>
        shape is CallShape.ClientStream ? (JsonFrames, MessagePackFrames) : (Json, MessagePack);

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

        // A handler abandoned at the end of its call may resume after the request is gone: it must not touch it.
        cancellation.ThrowIfCancellationRequested();
        var reader = context.Request.BodyReader;
        var buffered = state.UnconsumedBuffered;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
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
            if (newlyRead > 0 && streamLimit != long.MaxValue)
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

    // Every response write of one call. A stalled reader must not outlive RequestTimeout: a write
    // still pending at expiry aborts the connection, which never ends a 200 cleanly mid-body. A
    // 503 unavailable PROBLEM written after expiry gets TerminalWriteDeadline (OT-SES-825 /
    // OT-SES-824) to be taken; MESSAGE frames and file chunks do not get that window and must not
    // start after expiry.
    private sealed class ResponseDeadline(
        HttpContext context,
        string operationKey,
        CancellationTokenSource? expiry,
        TimeSpan terminalWriteDeadline,
        TimeProvider timeProvider
    )
    {
        private readonly CancellationToken _requestAborted = context.RequestAborted;

        internal bool IsTimedOut =>
            expiry is { IsCancellationRequested: true } && !_requestAborted.IsCancellationRequested;

        // A write cancelled by the client alone propagates. One cancelled by the RequestTimeout
        // abort is a failed response write.
        internal bool IsClientAbort =>
            _requestAborted.IsCancellationRequested
            && expiry is not { IsCancellationRequested: true };

        internal async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes)
        {
            if (IsTimedOut)
            {
                Abort();
                throw new OperationCanceledException(expiry!.Token);
            }

            using var abort = expiry is { } deadline ? deadline.Token.Register(Abort) : default;
            await context.Response.Body.WriteAsync(bytes, _requestAborted).ConfigureAwait(false);
        }

        // The OT-SES-401 / OT-SES-825 PROBLEM after RequestTimeout: TerminalWriteDeadline, then abort.
        internal async ValueTask WriteProblemAsync(ReadOnlyMemory<byte> bytes)
        {
            using var afterExpiry = expiry is { IsCancellationRequested: true }
                ? new CancellationTokenSource(terminalWriteDeadline, timeProvider)
                : null;
            using var abort = (afterExpiry ?? expiry) is { } deadline
                ? deadline.Token.Register(Abort)
                : default;
            await context.Response.Body.WriteAsync(bytes, _requestAborted).ConfigureAwait(false);
        }

        private void Abort()
        {
            if (GetLogger(context) is { } logger)
            {
                RestLog.ResponseWriteTimedOut(logger, operationKey);
            }

            context.Abort();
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

    // The allowed-origin list (OT-SES-012, OT-SES-832) lives in the CORS registration, not in the host options. With no
    // registration, every browser origin is refused.
    private static async ValueTask<bool> OriginAllowedAsync(
        HttpContext context,
        string origin,
        string? policyName
    )
    {
        var source = context.RequestServices.GetService<OpenTransportOriginSource>();
        if (source is null)
        {
            return false;
        }

        try
        {
            return await source
                .IsOriginAllowedAsync(
                    origin,
                    RequestOrigin.OwnOrigin(context),
                    context,
                    policyName,
                    enforceTimeout: true,
                    context.RequestAborted
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !context.RequestAborted.IsCancellationRequested
            )
        {
            // A policy that throws (or times out) refuses the request (design section 5); the fault is logged, not swallowed.
            if (GetLogger(context) is { } logger)
            {
                RestLog.OriginPolicyFailed(logger, exception);
            }

            return false;
        }
    }

    private static async Task WritePreflightAsync(
        HttpContext context,
        string method,
        string? policyName,
        bool isFileDownload,
        bool isRawFileUpload
    )
    {
        var origin =
            context.Request.Headers.Origin.Count == 1 ? context.Request.Headers.Origin[0] : null;
        if (
            origin is null
            || !await OriginAllowedAsync(context, origin, policyName).ConfigureAwait(false)
        )
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlAllowMethods = method;
        context.Response.Headers.AccessControlAllowHeaders = isRawFileUpload
            ? "Authorization, Content-Type, Accept, Content-Disposition"
            : "Authorization, Content-Type, Accept";
        context.Response.Headers.AccessControlExposeHeaders = isFileDownload
            ? "Allow, WWW-Authenticate, Content-Disposition"
            : "Allow, WWW-Authenticate";
        context.Response.Headers.Append("Vary", "Origin");
    }

    // Marks an actual response as dependent on Origin and attaches the CORS headers for an allowed
    // one (OT-SES-832). False, with no CORS header, unless every host's policy allows the origin.
    private static async ValueTask<bool> ApplyOriginAsync(
        HttpContext context,
        List<RestHostOptions> hosts,
        bool isFileDownload = false
    )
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

        for (var i = 0; i < hosts.Count; i++)
        {
            var policyName = hosts[i].CorsPolicyName;
            var alreadyChecked = false;
            for (var j = 0; j < i; j++)
            {
                if (string.Equals(hosts[j].CorsPolicyName, policyName, StringComparison.Ordinal))
                {
                    alreadyChecked = true;
                    break;
                }
            }

            if (alreadyChecked)
            {
                continue;
            }

            if (!await OriginAllowedAsync(context, origin, policyName).ConfigureAwait(false))
            {
                return false;
            }
        }

        context.Response.Headers.AccessControlAllowOrigin = origin;
        context.Response.Headers.AccessControlExposeHeaders = isFileDownload
            ? "Allow, WWW-Authenticate, Content-Disposition"
            : "Allow, WWW-Authenticate";
        return true;
    }

    private static Task WriteUnauthenticatedAsync(
        HttpContext context,
        RestCall? call = null,
        ResponseDeadline? response = null
    ) =>
        WriteProblemAsync(
            context,
            ProblemCodes.Unauthenticated,
            SessionCodecKind.Json,
            call,
            allow: null,
            challenge: true,
            response: response
        );

    private static async Task WriteProblemAsync(
        HttpContext context,
        Problem problem,
        SessionCodecKind codec,
        RestCall? call,
        string? allow,
        string? operationKey = null,
        bool challenge = false,
        ResponseDeadline? response = null
    )
    {
        if (call is not null && !call.TryBeginWrite(RestWrite.Last, stream: false))
        {
            return;
        }

        // Only on a response this write owns: a call that ended is answered by whoever ended it.
        if (challenge)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }

        var encoded = ProblemCodes.EncodeOrInternal(codec, problem);
        ReportDowngrade(context, operationKey, problem, encoded.Problem);
        SetProblemHead(context, encoded.Problem.Status, codec);
        if (allow is not null)
        {
            context.Response.Headers.Allow = allow;
        }

        await WriteAsync(
                context,
                call,
                encoded.Payload,
                CancellationToken.None,
                response,
                problem: true
            )
            .ConfigureAwait(false);
    }

    private static void SetProblemHead(HttpContext context, int status, SessionCodecKind codec)
    {
        // Every answer to a request that carried a credential, a refused one included (OT-SES-833).
        if (context.Request.Headers.Authorization.Count > 0)
        {
            context.Response.Headers.CacheControl = "no-store";
        }

        context.Response.StatusCode = status;
        context.Response.ContentType =
            codec == SessionCodecKind.MessagePack ? ProblemMessagePack : ProblemJson;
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
