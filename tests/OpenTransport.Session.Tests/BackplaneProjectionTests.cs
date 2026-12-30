// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class BackplaneProjectionTests
{
    private const string HUB_KEY = "v1/items";
    private const string CLIENT_CHANNEL_KEY = "v1/items/client";
    private const string NOTIFY_KEY = "v1/items/notify";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(SessionCodecKind.MessagePack)]
    [Arguments(SessionCodecKind.Json)]
    public async Task ProjectionDeliversDistinctPayloadsSuppressesFalseAndResetsOnThrow(
        SessionCodecKind codec
    )
    {
        var backplane = new InMemoryBackplane();
        var projection = new PerSubjectProjection();
        var services = new SingleServiceProvider<IPushProjection<ItemsHub, string>>(projection);
        await using var context = new HubContext<ItemsHub>(
            backplane,
            new ItemsGroupDescriptor(),
            services
        );

        await using var alice = SessionHarness.StartReady(
            codec: codec,
            validator: new FixedSubjectValidator("alice")
        );
        await alice.HandshakeAsync("member");
        await using var aliceGroups = new GroupManager<ItemsHub>(context);
        aliceGroups.BindSession(alice.Server);
        await aliceGroups.AddToGroupAsync("private-room");
        var aliceChannel = await OpenReadyClientChannelAsync(alice);

        await using var bob = SessionHarness.StartReady(
            codec: codec,
            validator: new FixedSubjectValidator("bob")
        );
        await bob.HandshakeAsync("member");
        await using var bobGroups = new GroupManager<ItemsHub>(context);
        bobGroups.BindSession(bob.Server);
        await bobGroups.AddToGroupAsync("private-room");
        var bobChannel = await OpenReadyClientChannelAsync(bob);

        await using var carol = SessionHarness.StartReady(
            codec: codec,
            validator: new FixedSubjectValidator("carol")
        );
        await carol.HandshakeAsync("member");
        await using var carolGroups = new GroupManager<ItemsHub>(context);
        carolGroups.BindSession(carol.Server);
        await carolGroups.AddToGroupAsync("private-room");
        var carolChannel = await OpenReadyClientChannelAsync(carol);

        await using var dave = SessionHarness.StartReady(
            codec: codec,
            validator: new FixedSubjectValidator("dave")
        );
        await dave.HandshakeAsync("member");
        await using var daveGroups = new GroupManager<ItemsHub>(context);
        daveGroups.BindSession(dave.Server);
        await daveGroups.AddToGroupAsync("private-room");
        var daveChannel = await OpenReadyClientChannelAsync(dave);

        await context
            .Clients.Group("private-room")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "secret-base"));

        var aliceFrame = await ReadWithTimeoutAsync(alice, aliceChannel);
        Expect.That(aliceFrame is not null && aliceFrame.Type == FrameType.Push, "alice push");
        Expect.That(
            ReadPushString(codec, aliceFrame!.Payload.Span, NOTIFY_KEY) == "view:alice:secret-base",
            "alice got projected payload"
        );
        Expect.That(
            !Encoding
                .UTF8.GetString(aliceFrame.Payload.Span)
                .Contains("private-room", StringComparison.Ordinal),
            "group name never on wire"
        );

        var bobFrame = await ReadWithTimeoutAsync(bob, bobChannel);
        Expect.That(bobFrame is not null && bobFrame.Type == FrameType.Push, "bob push");
        Expect.That(
            ReadPushString(codec, bobFrame!.Payload.Span, NOTIFY_KEY) == "view:bob:secret-base",
            "bob got distinct projected payload"
        );

        // dave threw in projection: channel reset internal-error, original value never sent.
        await dave.WaitPeerResetAsync(daveChannel, StreamResetCode.InternalError);

        // carol returned false in projection: read carolChannel directly after a follow-up marker.
        projection.AllowCarol = true;
        await context
            .Clients.Group("private-room")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "after-suppressed"));

        var carolFrame = await ReadWithTimeoutAsync(carol, carolChannel);
        Expect.That(carolFrame is not null && carolFrame.Type == FrameType.Push, "carol marker");
        Expect.That(
            ReadPushString(codec, carolFrame!.Payload.Span, NOTIFY_KEY)
                == "view:carol:after-suppressed",
            "first frame on carol channel is marker, never suppressed value"
        );
    }

    [Test]
    public async Task ProjectionSkipsAnonymousRecipientWithoutSendingOriginal()
    {
        var backplane = new InMemoryBackplane();
        var calledCount = 0;
        string? seenSubject = null;
        var projection = new RecordingProjection(principal =>
        {
            calledCount++;
            seenSubject = principal.Subject;
            return true;
        });
        var services = new SingleServiceProvider<IPushProjection<ItemsHub, string>>(projection);
        await using var context = new HubContext<ItemsHub>(
            backplane,
            new ItemsGroupDescriptor(),
            services
        );

        // Anonymous sessions may join groups, but OT-CAT-120 / OT-SES-226 refuse a client channel OPEN
        // without a principal. The projection path must still skip them and never send the original.
        var anonPair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var anonServer = new SessionServer(
            anonPair.Server,
            new SessionOptions { AllowAnonymous = true, TimeProvider = TimeProvider.System },
            new FixedSubjectValidator("unused"),
            new AnonymousPushCatalog()
        );
        anonServer.Start();
        await HandshakeRawAsync(anonPair.Client, SessionCodecKind.MessagePack, token: null);
        Expect.That(anonServer.Principal is null, "anonymous session has null principal");
        await using var anonGroups = new GroupManager<ItemsHub>(context);
        anonGroups.BindSession(anonServer);
        await anonGroups.AddToGroupAsync("public-room");

        await using var authed = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("alice")
        );
        await authed.HandshakeAsync("member");
        await using var authedGroups = new GroupManager<ItemsHub>(context);
        authedGroups.BindSession(authed.Server);
        await authedGroups.AddToGroupAsync("public-room");
        var authedChannel = await OpenReadyClientChannelAsync(authed);

        await context
            .Clients.Group("public-room")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "sensitive"));

        var authedFrame = await ReadWithTimeoutAsync(authed, authedChannel);
        Expect.That(
            calledCount == 1 && seenSubject == "alice",
            "projection ran only for authenticated recipient"
        );
        Expect.That(
            authedFrame is not null
                && authedFrame.Type == FrameType.Push
                && ReadPushString(
                    SessionCodecKind.MessagePack,
                    authedFrame.Payload.Span,
                    NOTIFY_KEY
                ) == "sensitive",
            "authed got projected value"
        );

        // Anonymous recipients are skipped before PushAsync (Principal is null). calledCount above
        // is the observable proof: TryProject never ran for the anonymous member, so HubContext
        // never attempted to deliver the original unprojected value to that session.
        Expect.That(
            calledCount == 1,
            "anonymous recipient remained skipped after authenticated delivery completed"
        );
    }

    [Test]
    public async Task UnresolvableProjectionResetsAllRecipientsReportsFailureAndNeverLeaksOriginal()
    {
        var backplane = new InMemoryBackplane();
        var services = new ThrowingServiceProvider();
        await using var context = new HubContext<ItemsHub>(
            backplane,
            new ItemsGroupDescriptor(),
            services
        );
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        context.DeliveryFailed += ex => reported.TrySetResult(ex);

        await using var alice = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("alice")
        );
        await alice.HandshakeAsync("member");
        await using var aliceGroups = new GroupManager<ItemsHub>(context);
        aliceGroups.BindSession(alice.Server);
        await aliceGroups.AddToGroupAsync("private-room");
        var aliceChannel = await OpenReadyClientChannelAsync(alice);

        await using var bob = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("bob")
        );
        await bob.HandshakeAsync("member");
        await using var bobGroups = new GroupManager<ItemsHub>(context);
        bobGroups.BindSession(bob.Server);
        await bobGroups.AddToGroupAsync("private-room");
        var bobChannel = await OpenReadyClientChannelAsync(bob);

        await context
            .Clients.Group("private-room")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "secret"));

        await alice.WaitPeerResetAsync(aliceChannel, StreamResetCode.InternalError);
        await bob.WaitPeerResetAsync(bobChannel, StreamResetCode.InternalError);
        var ex = await reported.Task.WaitAsync(Bound);
        Expect.That(ex is InvalidOperationException, "resolution failure reported");
    }

    [Test]
    public async Task ThrowingWriteForProjectedRecipientResetsOnlyThatRecipient()
    {
        var backplane = new InMemoryBackplane();
        var services = new SingleServiceProvider<IPushProjection<ItemsHub, string>>(
            new PerSubjectProjection()
        );
        await using var context = new HubContext<ItemsHub>(
            backplane,
            new ThrowingWriteGroupDescriptor("view:dave-write:"),
            services
        );
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        context.DeliveryFailed += ex => reported.TrySetResult(ex);

        await using var alice = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("alice")
        );
        await alice.HandshakeAsync("member");
        await using var aliceGroups = new GroupManager<ItemsHub>(context);
        aliceGroups.BindSession(alice.Server);
        await aliceGroups.AddToGroupAsync("room-enc");
        var aliceChannel = await OpenReadyClientChannelAsync(alice);

        await using var bad = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("dave-write")
        );
        await bad.HandshakeAsync("member");
        await using var badGroups = new GroupManager<ItemsHub>(context);
        badGroups.BindSession(bad.Server);
        await badGroups.AddToGroupAsync("room-enc");
        var badChannel = await OpenReadyClientChannelAsync(bad);

        await context
            .Clients.Group("room-enc")
            .SendAsync(NOTIFY_KEY, (c, o) => WriteString(c, o, "payload"));

        var aliceFrame = await ReadWithTimeoutAsync(alice, aliceChannel);
        Expect.That(
            aliceFrame is not null
                && aliceFrame.Type == FrameType.Push
                && ReadPushString(SessionCodecKind.MessagePack, aliceFrame.Payload.Span, NOTIFY_KEY)
                    == "view:alice:payload",
            "healthy recipient received projected payload"
        );
        await bad.WaitPeerResetAsync(badChannel, StreamResetCode.InternalError);
        var ex = await reported.Task.WaitAsync(Bound);
        Expect.That(ex is InvalidOperationException, "write failure reported");
    }

    [Test]
    public async Task MutableValueIsDecodedFreshPerProjectedRecipient()
    {
        var backplane = new InMemoryBackplane();
        var services = new SingleServiceProvider<IPushProjection<MutableHub, byte[]>>(
            new MutatingBytesProjection()
        );
        await using var context = new HubContext<MutableHub>(
            backplane,
            new MutableGroupDescriptor(),
            services
        );

        await using var alice = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("alice")
        );
        await alice.HandshakeAsync("member");
        await using var aliceGroups = new GroupManager<MutableHub>(context);
        aliceGroups.BindSession(alice.Server);
        await aliceGroups.AddToGroupAsync("room-mut");
        var aliceChannel = await OpenReadyClientChannelAsync(alice);

        await using var bob = SessionHarness.StartReady(
            validator: new FixedSubjectValidator("bob")
        );
        await bob.HandshakeAsync("member");
        await using var bobGroups = new GroupManager<MutableHub>(context);
        bobGroups.BindSession(bob.Server);
        await bobGroups.AddToGroupAsync("room-mut");
        var bobChannel = await OpenReadyClientChannelAsync(bob);

        await context
            .Clients.Group("room-mut")
            .SendAsync(
                NOTIFY_KEY,
                (c, o) =>
                {
                    new MessagePackWriter(o).WriteBytes(new byte[] { 10 });
                    return WireReason.None;
                }
            );

        var aliceFrame = await ReadWithTimeoutAsync(alice, aliceChannel);
        var bobFrame = await ReadWithTimeoutAsync(bob, bobChannel);
        Expect.That(ReadPushByte(aliceFrame!.Payload.Span) == 11, "alice got 10 + 1");
        Expect.That(ReadPushByte(bobFrame!.Payload.Span) == 11, "bob also got fresh 10 + 1");
    }

    private static async Task HandshakeRawAsync(
        IDuplexSession client,
        SessionCodecKind codec,
        string? token
    )
    {
        await client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Hello,
                codec,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            ),
            CancellationToken.None
        );
        await client.Control.WriteAsync(
            FrameBytes.Encode(
                FrameType.Authenticate,
                codec,
                (c, o) => ProtocolCodec.WriteAuthenticate(c, o, new Authenticate(token))
            ),
            CancellationToken.None
        );
        using var cts = new CancellationTokenSource(Bound);
        var raw = await client.Control.ReadAsync(cts.Token);
        Expect.That(raw.Length > 0, "received AUTHENTICATED frame");
    }

    private static async Task<IDuplexStream> OpenReadyClientChannelAsync(SessionHarness harness)
    {
        var channel = await harness.OpenOperationAsync(CLIENT_CHANNEL_KEY);
        await harness.WriteEndAsync(channel);
        using var cts = new CancellationTokenSource(Bound);
        var ready = await harness.Server.WhenClientChannelReadyAsync(HUB_KEY, cts.Token);
        Expect.That(ready, "client channel ready");
        return channel;
    }

    private static async Task<SessionFrame?> ReadWithTimeoutAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        using var cts = new CancellationTokenSource(Bound);
        return await harness.ReadStreamAsync(stream).WaitAsync(cts.Token);
    }

    private static WireReason WriteString(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        string value
    ) =>
        codec == SessionCodecKind.MessagePack
            ? new MessagePackWriter(output).WriteString(value)
            : new JsonWriter(output).WriteString(value);

    private static string ReadPushString(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload,
        string expectedOperation
    )
    {
        var reason = ProtocolCodec.ReadPush(codec, payload, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"ReadPush: {reason}");
        Expect.That(push!.Operation == expectedOperation, "push operation matched");
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(push.ValuePayload.Span);
            Expect.That(
                ProtocolText.ReadString(ref reader, out var text) == WireReason.None
                    && text is not null
                    && reader.Finish() == WireReason.None,
                "MP string decoded"
            );
            return text!;
        }

        var json = new JsonReader(push.ValuePayload.Span);
        Expect.That(
            ProtocolText.ReadString(ref json, out var jsonText) == WireReason.None
                && jsonText is not null
                && json.Finish() == WireReason.None,
            "JSON string decoded"
        );
        return jsonText!;
    }

    private static byte ReadPushByte(ReadOnlySpan<byte> payload)
    {
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, payload, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"ReadPush: {reason}");
        var reader = new MessagePackReader(push!.ValuePayload.Span);
        Expect.That(
            reader.ReadBytes(out var bytes) == WireReason.None
                && bytes.Length == 1
                && reader.Finish() == WireReason.None,
            "MP byte decoded"
        );
        return bytes[0];
    }

    private static WireReason ReadString(
        SessionCodecKind codec,
        ReadOnlySpan<byte> input,
        out string value
    )
    {
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(input);
            var reason = ProtocolText.ReadString(ref reader, out var text);
            if (reason != WireReason.None || text is null)
            {
                value = string.Empty;
                return reason == WireReason.None ? WireReason.WrongType : reason;
            }

            reason = reader.Finish();
            if (reason != WireReason.None)
            {
                value = string.Empty;
                return reason;
            }

            value = text;
            return WireReason.None;
        }

        value = string.Empty;
        return WireReason.WrongType;
    }

    private sealed class ItemsHub
    {
        internal static readonly ItemsHub Instance = new();
    }

    private sealed class MutableHub
    {
        internal static readonly MutableHub Instance = new();
    }

    private sealed class AnonymousPushCatalog : IOperationCatalog
    {
        public string Version => "2.1";

        public bool TryGet(string key, out OperationDescriptor? operation)
        {
            operation = key switch
            {
                CLIENT_CHANNEL_KEY => new OperationDescriptor(
                    CLIENT_CHANNEL_KEY,
                    CallShape.ClientChannel,
                    [],
                    [],
                    HUB_KEY
                ),
                NOTIFY_KEY => new OperationDescriptor(NOTIFY_KEY, CallShape.Push, [], [], HUB_KEY),
                _ => null,
            };
            return operation is not null;
        }
    }

    private sealed class ItemsGroupDescriptor : IOpenTransportHubGroupDescriptor<ItemsHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        )
        {
            if (!string.Equals(operationKey, NOTIFY_KEY, StringComparison.Ordinal))
            {
                return false;
            }

            return delivery.Deliver<string>(
                operationKey,
                messagePackValue,
                ReadString,
                WriteString
            );
        }
    }

    private sealed class ThrowingWriteGroupDescriptor(string failPrefix)
        : IOpenTransportHubGroupDescriptor<ItemsHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        )
        {
            if (!string.Equals(operationKey, NOTIFY_KEY, StringComparison.Ordinal))
            {
                return false;
            }

            return delivery.Deliver<string>(
                operationKey,
                messagePackValue,
                ReadString,
                (codec, output, value) =>
                {
                    if (value.StartsWith(failPrefix, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("encode failed");
                    }

                    return WriteString(codec, output, value);
                }
            );
        }
    }

    private sealed class MutableGroupDescriptor : IOpenTransportHubGroupDescriptor<MutableHub>
    {
        public string HubKey => HUB_KEY;

        public bool TryDispatch(
            string operationKey,
            ReadOnlySpan<byte> messagePackValue,
            IOpenTransportPushDelivery delivery
        )
        {
            if (!string.Equals(operationKey, NOTIFY_KEY, StringComparison.Ordinal))
            {
                return false;
            }

            return delivery.Deliver<byte[]>(
                operationKey,
                messagePackValue,
                static (SessionCodecKind codec, ReadOnlySpan<byte> input, out byte[] value) =>
                {
                    if (codec == SessionCodecKind.MessagePack)
                    {
                        var reader = new MessagePackReader(input);
                        var reason = reader.ReadBytes(out var bytes);
                        if (reason != WireReason.None)
                        {
                            value = [];
                            return reason;
                        }

                        var copy = bytes.ToArray();
                        reason = reader.Finish();
                        if (reason != WireReason.None)
                        {
                            value = [];
                            return reason;
                        }

                        value = copy;
                        return WireReason.None;
                    }

                    value = [];
                    return WireReason.WrongType;
                },
                static (_, output, value) =>
                {
                    new MessagePackWriter(output).WriteBytes(value);
                    return WireReason.None;
                }
            );
        }
    }

    private sealed class PerSubjectProjection : IPushProjection<ItemsHub, string>
    {
        internal bool AllowCarol;

        public bool TryProject(
            string groupName,
            SessionPrincipal recipient,
            string value,
            [MaybeNullWhen(false)] out string projected
        )
        {
            if (recipient.Subject == "dave")
            {
                throw new InvalidOperationException("projection failure");
            }

            if (recipient.Subject == "carol" && !AllowCarol)
            {
                projected = null;
                return false;
            }

            projected = $"view:{recipient.Subject}:{value}";
            return true;
        }
    }

    private sealed class RecordingProjection(Func<SessionPrincipal, bool> decide)
        : IPushProjection<ItemsHub, string>
    {
        public bool TryProject(
            string groupName,
            SessionPrincipal recipient,
            string value,
            [MaybeNullWhen(false)] out string projected
        )
        {
            projected = value;
            return decide(recipient);
        }
    }

    private sealed class MutatingBytesProjection : IPushProjection<MutableHub, byte[]>
    {
        public bool TryProject(
            string groupName,
            SessionPrincipal recipient,
            byte[] value,
            [MaybeNullWhen(false)] out byte[] projected
        )
        {
            value[0]++;
            projected = value;
            return true;
        }
    }

    private sealed class SingleServiceProvider<T>(T instance) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(T) ? instance : null;
    }

    private sealed class ThrowingServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            throw new InvalidOperationException("projection resolution failed");
    }

    private sealed class FixedSubjectValidator(string subject) : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal(subject, "https://issuer.example", ["member"], now),
                    now.AddHours(1)
                )
            );
    }
}
