// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Anonymous sessions (OT-SES-226): an <c>AUTHENTICATE</c> with a null token. The server opts in with
/// <see cref="SessionOptions.AllowAnonymous"/>; without it a null token is refused as a bad token. An anonymous session
/// has no principal, the credential cap as its lifetime, opens only an operation the catalog marks anonymous
/// (OT-SES-316, <c>AnonymousOperationTests</c>) and cannot be refreshed (OT-SES-250).
/// </summary>
internal sealed class AnonymousSessionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Scenario <c>session.json::anonymous-session</c>, step by step: <c>AUTHENTICATED</c> carries the one-hour cap,
    /// the <c>OPEN</c> of <c>v1/items/get/{id}</c> is a <c>PROBLEM</c> 401 <c>unauthenticated</c> and the session stays
    /// up, and a <c>REFRESH</c> closes <c>protocol-violation</c>. The validator is never consulted.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousSession_OtSes226(SessionTransportKind transport)
    {
        var validator = new CountingValidator();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator,
            allowAnonymous: true
        );
        var authenticated = await harness.HandshakeAsync(null).ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 3_600_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(harness.Server.Principal is null, "an anonymous session has a principal");
        Expect.That(
            harness.Server.Expiry == SessionHarness.Start.AddHours(1),
            $"expiry {harness.Server.Expiry}"
        );
        Expect.That(validator.Calls == 0, $"the validator ran {validator.Calls} times");

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var refusal = harness.ReadProblem(problem!);
        Expect.That(
            refusal.Status == 401 && refusal.Title == "unauthenticated",
            $"{refusal.Status} {refusal.Title}"
        );
        Expect.That(harness.Handler.EnteredCount == 0, "the handler ran for an anonymous OPEN");
        Expect.That(harness.Server.CloseCode is null, "the refused OPEN closed the session");

        await harness.WriteRefreshAsync("member").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
        Expect.That(validator.Calls == 0, $"the refresh was validated {validator.Calls} times");
        Expect.That(harness.Server.Principal is null, "the refresh set a principal");
    }

    /// <summary>
    /// OT-SES-226 says <c>AUTHENTICATED</c> carries the maximum credential lifetime as <c>expiresIn</c>: exactly the cap,
    /// not the cap less what the handshake took. The clock moves one millisecond at every read (as a real one does between
    /// the first read and the send), and the value is still the cap; the session's expiry is the cap from the moment of the
    /// send, so the client's reading of <c>expiresIn</c> and the server's end of the session agree (GitHub issue #103).
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousExpiresInIsExactlyTheCapWhenTheClockMoves_OtSes226(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            allowAnonymous: true
        );
        harness.Time.ReadStep = TimeSpan.FromMilliseconds(1);
        var authenticated = await harness.HandshakeAsync(null).ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 3_600_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(
            harness.Server.Expiry > SessionHarness.Start.AddHours(1),
            $"expiry {harness.Server.Expiry} is not the cap from the moment of the send"
        );
    }

    /// <summary>
    /// Scenario <c>session.json::anonymous-expiry-from-authenticated</c>, step by step: the clock moves two seconds between
    /// the arrival of <c>AUTHENTICATE</c> and the answer, <c>expiresIn</c> is still the cap exactly, and the session's
    /// expiry is the cap from the send.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousExpiryIsMeasuredFromTheSendOfAuthenticated_OtSes226(
        SessionTransportKind transport
    )
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.Create(
            transport: transport,
            holdAuthentication: hold.Task,
            allowAnonymous: true
        );
        harness.Server.Start();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync(null).ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        harness.Time.Advance(TimeSpan.FromMilliseconds(2000));
        hold.SetResult();
        var authenticated = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
        var body = harness.ReadAuthenticated(authenticated!);
        Expect.That(body.ExpiresInMicroseconds == 3_600_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(
            harness.Server.Expiry == SessionHarness.Start.AddSeconds(2).AddHours(1),
            $"expiry {harness.Server.Expiry}"
        );
    }

    /// <summary>
    /// Anonymous is off by default: a null token is refused as a bad token (OT-SES-226, OT-SES-221), a
    /// <c>PROBLEM</c> 401 <c>unauthenticated</c> then the close <c>unauthenticated</c>, and the validator is not asked.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousAuthenticateWithoutOptInIsRefused_OtSes226(
        SessionTransportKind transport
    )
    {
        var validator = new CountingValidator();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync(null).ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
        Expect.That(!harness.Server.IsReady, "a refused anonymous session became ready");
        Expect.That(harness.Server.Principal is null, "a refusal set a principal");
        Expect.That(validator.Calls == 0, $"the validator ran {validator.Calls} times");
    }

    /// <summary>
    /// An anonymous session ends at its expiry, the credential cap, plus the grace (OT-SES-226, OT-SES-225).
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousSessionClosesAuthExpiredAtTheCapPlusGrace_OtSes226(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: new CountingValidator(),
            allowAnonymous: true
        );
        await harness.HandshakeAsync(null).ConfigureAwait(false);
        harness.Time.Advance(
            TimeSpan.FromHours(1)
                + TimeSpan.FromSeconds(SessionLimits.ExpiryGraceSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(harness.Server.CloseCode is null, "closed before the cap plus grace");
        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// A client built without a token source, or whose source returns <see langword="null"/> for
    /// <c>AUTHENTICATE</c>, opens an anonymous session: its <c>AUTHENTICATE</c> carries null, it reads the cap as its
    /// lifetime, it never schedules a <c>REFRESH</c> (OT-SES-250) or asks its source again, and an explicit refresh is
    /// refused locally without a frame.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, false)]
    [Arguments(SessionTransportKind.WebSocket, false)]
    [Arguments(SessionTransportKind.WebTransport, true)]
    [Arguments(SessionTransportKind.WebSocket, true)]
    public async Task AnonymousClientSendsNullAndNeverRefreshes_OtSes226(
        SessionTransportKind transport,
        bool hasProvider
    )
    {
        var calls = 0;
        AccessTokenProvider? tokens = hasProvider
            ? (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<string?>(null);
            }
            : null;
        var time = new ManualTimeProvider(SessionHarness.Start);
        var duplex = new MemoryDuplexPair(transport);
        await using var client = new SessionClient(
            duplex.Client,
            new SessionClientOptions { CatalogVersion = "2.1", TimeProvider = time },
            tokens
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        var hello = await ReadServerControlAsync(duplex).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var authenticate = await ReadServerControlAsync(duplex).ConfigureAwait(false);
        Expect.That(authenticate is { Type: FrameType.Authenticate }, $"got {authenticate?.Type}");
        var reason = ProtocolCodec.ReadAuthenticate(
            duplex.Server.Codec,
            authenticate!.Payload.Span,
            out var authenticateValue
        );
        Expect.That(reason == WireReason.None, $"{reason}");
        Expect.That(authenticateValue is { Token: null }, "AUTHENTICATE carried a token");
        await WriteServerControlAsync(
                duplex,
                FrameType.Hello,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            )
            .ConfigureAwait(false);
        await WriteServerControlAsync(
                duplex,
                FrameType.Authenticated,
                (c, o) => ProtocolCodec.WriteAuthenticated(c, o, new Authenticated(3_600_000_000))
            )
            .ConfigureAwait(false);
        await handshake.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(client.Lifetime == TimeSpan.FromHours(1), $"{client.Lifetime}");

        time.Advance(TimeSpan.FromHours(1));
        var refused = false;
        try
        {
            await client.RefreshAuthenticationAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            refused = true;
        }

        Expect.That(refused, "an anonymous client sent a REFRESH");
        await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        var next = await ReadServerControlAsync(duplex).ConfigureAwait(false);
        Expect.That(next is null, $"the anonymous client wrote {next?.Type}");
        Expect.That(calls == (hasProvider ? 1 : 0), $"provider calls {calls}");
    }

    /// <summary>
    /// An empty string is not "no token" (OT-SES-226) and not a usable token: it fails the handshake with
    /// <see cref="InvalidOperationException"/>, closes <see cref="SessionCloseCode.InternalError"/>, and writes no
    /// <c>AUTHENTICATE</c> (OT-SES-228).
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task EmptyInitialTokenFailsHandshakeWithInternalError_OtSes228(
        SessionTransportKind transport
    )
    {
        var duplex = new MemoryDuplexPair(transport);
        await using var client = new SessionClient(
            duplex.Client,
            new SessionClientOptions { CatalogVersion = "2.1" },
            static (_, _) => new ValueTask<string?>(string.Empty)
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        var hello = await ReadServerControlAsync(duplex).ConfigureAwait(false);
        Expect.That(hello?.Type == FrameType.Hello, $"got {hello?.Type}");

        Exception? thrown = null;
        try
        {
            await handshake.WaitAsync(Bound).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "an empty initial token did not fail the handshake");
        Expect.That(
            client.CloseCode == SessionCloseCode.InternalError,
            $"client close code {client.CloseCode}"
        );
        Expect.That(
            duplex.Server.CloseCode == SessionCloseCode.InternalError,
            $"server close code {duplex.Server.CloseCode}"
        );
        var next = await ReadServerControlAsync(duplex).ConfigureAwait(false);
        Expect.That(next is null, $"an AUTHENTICATE followed the empty token: {next?.Type}");
    }

    private static async Task<SessionFrame?> ReadServerControlAsync(MemoryDuplexPair duplex)
    {
        var raw = await duplex
            .Server.Control.ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            duplex.Server.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None, $"control read {reason.ToCode()}");
        return frame;
    }

    private static Task WriteServerControlAsync(
        MemoryDuplexPair duplex,
        FrameType type,
        Func<SessionCodecKind, System.Buffers.IBufferWriter<byte>, WireReason> write
    ) =>
        duplex
            .Server.Control.WriteAsync(
                FrameBytes.Encode(type, duplex.Server.Codec, write),
                CancellationToken.None
            )
            .AsTask();

    /// <summary>The fixture validator, counting every call so a test proves a null token never reaches it.</summary>
    private sealed class CountingValidator : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return _inner.ValidateAsync(token, now, cancellationToken);
        }
    }
}
