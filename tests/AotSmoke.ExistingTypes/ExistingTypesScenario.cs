// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Acme.Links.Contracts;
using OpenTransport.Session;

namespace Acme.Links;

/// <summary>
/// A hub whose DTOs are hand-written in a Contracts project (<c>tests/AotSmoke.ExistingTypes.Contracts</c>), run end to
/// end on the stubs that <c>opentransport-gen</c> wrote with <c>--types-namespace</c>: a duplex call of a flat record, a
/// server stream of a union and a unary call of a <c>[Flags]</c> enum, over the in-memory session transport, on both
/// codecs. Typed code only, no reflection: the same file is published with <c>PublishAot</c> by
/// <c>tests/AotSmoke.ExistingTypes</c> and compiled next to the generated output by the generator tests.
/// </summary>
internal static class ExistingTypesScenario
{
    private static readonly Guid _linkId = Guid.Parse("7d2c5b1a-3e4f-4a6b-8c9d-0e1f2a3b4c5d");

    /// <summary>The failures of the scenario, empty when every check held.</summary>
    internal static async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
        {
            await ADuplexCallEchoesTheFlatRecordAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
            await AServerStreamCarriesTheUnionAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
            await AUnaryCallRoundTripsEveryCombinationOfTheFlagsAsync(
                    codec,
                    failures,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await AFlagsBitOutsideTheMaskIsRefusedOnWriteAndOnReadAsync(
                    codec,
                    failures,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return failures;
    }

    /// <summary>
    /// The bits of <see cref="ConnectorOperations"/> that a member declares are 1, 2 and 8 (4 has no member), so these
    /// are all eight sets of those bits: zero, each bit, the composite member, and every union of them.
    /// </summary>
    private static readonly ConnectorOperations[] _declaredCombinations =
    [
        ConnectorOperations.None,
        ConnectorOperations.Read,
        ConnectorOperations.Write,
        ConnectorOperations.ReadWrite,
        ConnectorOperations.Delete,
        ConnectorOperations.Read | ConnectorOperations.Delete,
        ConnectorOperations.Write | ConnectorOperations.Delete,
        ConnectorOperations.ReadWrite | ConnectorOperations.Delete,
    ];

    /// <summary>The integers a flags value must never carry: the undeclared bit 4 alone and with a declared one, a bit above the mask, the highest positive one-byte integer and a negative.</summary>
    private static readonly int[] _undeclaredBits = [4, 5, 16, 127, -1];

    private static async Task AUnaryCallRoundTripsEveryCombinationOfTheFlagsAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(codec, cancellationToken).ConfigureAwait(false);
        try
        {
            var client = new ConnectorsHubClient(connected.Client);
            foreach (var operations in _declaredCombinations)
            {
                foreach (
                    ConnectorOperations? revoked in new ConnectorOperations?[] { null, operations }
                )
                {
                    var sent = new ConnectorGrantDto
                    {
                        Connector = "mail",
                        Operations = operations,
                        Revoked = revoked,
                    };
                    var received = await client
                        .GrantAsync(sent, cancellationToken)
                        .ConfigureAwait(false);
                    if (received != sent)
                    {
                        failures.Add($"{codec} flags: {(int)operations} came back as {received}");
                    }
                }
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AFlagsBitOutsideTheMaskIsRefusedOnWriteAndOnReadAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(codec, cancellationToken).ConfigureAwait(false);
        try
        {
            var client = new ConnectorsHubClient(connected.Client);
            foreach (var bits in _undeclaredBits)
            {
                // the writer of the client refuses it, so nothing reaches the server
                var refused = false;
                try
                {
                    await client
                        .GrantAsync(
                            new ConnectorGrantDto
                            {
                                Connector = "mail",
                                Operations = (ConnectorOperations)bits,
                            },
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (ex.Message == "flags-mask")
                {
                    refused = true;
                }

                if (!refused)
                {
                    failures.Add($"{codec} flags: the client wrote {bits}");
                }

                // the reader of the server refuses it: the bytes are a valid message whose flags integer is replaced
                var answer = await GrantRawAsync(
                        connected,
                        WithOperations(codec, bits),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (answer != ProblemCodes.InvalidData.Title)
                {
                    failures.Add($"{codec} flags: the server answered {answer} to {bits}");
                }
            }

            var accepted = await GrantRawAsync(
                    connected,
                    WithOperations(codec, (int)ConnectorOperations.Delete),
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (accepted != nameof(FrameType.Message) || connected.Connectors.Calls != 1)
            {
                failures.Add(
                    $"{codec} flags: the unchanged message was answered {accepted}, with {connected.Connectors.Calls} call(s) of the host"
                );
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The encoding of a grant whose <c>operations</c> integer is <paramref name="bits"/>, whatever the codec of the flags
    /// type would accept. Two valid grants that differ only in that integer (1 and 8, one digit or one byte each) show where
    /// it is, so nothing here depends on how the codec lays an object out.
    /// </summary>
    private static byte[] WithOperations(SessionCodecKind codec, int bits)
    {
        var read = Encode(codec, ConnectorOperations.Read);
        var delete = Encode(codec, ConnectorOperations.Delete);
        var at = -1;
        for (var i = 0; i < read.Length; i++)
        {
            if (read[i] != delete[i])
            {
                if (at >= 0)
                {
                    throw new InvalidOperationException(
                        "the two encodings differ in more than a byte"
                    );
                }

                at = i;
            }
        }

        if (at < 0 || read.Length != delete.Length)
        {
            throw new InvalidOperationException("the two encodings do not differ in one byte");
        }

        return codec == SessionCodecKind.Json
            ?
            [
                .. delete[..at],
                .. Encoding.ASCII.GetBytes(bits.ToString(CultureInfo.InvariantCulture)),
                .. delete[(at + 1)..],
            ]
            : [.. delete[..at], unchecked((byte)(sbyte)bits), .. delete[(at + 1)..]];
    }

    private static byte[] Encode(SessionCodecKind codec, ConnectorOperations operations)
    {
        var output = new ArrayBufferWriter<byte>();
        var grant = new ConnectorGrantDto { Connector = "mail", Operations = operations };
        var reason =
            codec == SessionCodecKind.Json
                ? OpenTransport.Serialization.Generated.ConnectorGrantDtoCodec.Json.Write(
                    grant,
                    output
                )
                : OpenTransport.Serialization.Generated.ConnectorGrantDtoCodec.MessagePack.Write(
                    grant,
                    output
                );
        if (reason != OpenTransport.Serialization.WireReason.None)
        {
            throw new InvalidOperationException("the valid grant is refused: " + reason);
        }

        return output.WrittenSpan.ToArray();
    }

    /// <summary>Calls <c>Grant</c> with the bytes as they are and returns the title of the problem the server answered, or the type of the frame when it is not a problem.</summary>
    private static async Task<string> GrantRawAsync(
        Connected connected,
        byte[] payload,
        CancellationToken cancellationToken
    )
    {
        var stream = await connected
            .Client.OpenCallAsync(new Open(LinksCatalog.Op_Connectors_Grant, []), cancellationToken)
            .ConfigureAwait(false);
        var frames = new ArrayBufferWriter<byte>();
        FrameCodec.Write(frames, new SessionFrame(FrameType.Message, payload));
        await stream.WriteAsync(frames.WrittenMemory, cancellationToken).ConfigureAwait(false);
        frames.Clear();
        FrameCodec.Write(frames, SessionFrame.End);
        await stream.WriteAsync(frames.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (
            FrameCodec.TryRead(
                raw.Span,
                connected.Client.Transport,
                SessionLimits.MessagePayload,
                out var answer,
                out _
            ) != FrameReason.None
            || answer is null
        )
        {
            return "no frame";
        }

        if (answer.Type != FrameType.Problem)
        {
            return answer.Type.ToString();
        }

        return
            ProtocolCodec.ReadProblem(connected.Client.Codec, answer.Payload.Span, out var problem)
                == OpenTransport.Serialization.WireReason.None
            && problem is not null
            ? problem.Title
            : "unreadable problem";
    }

    private static async Task ADuplexCallEchoesTheFlatRecordAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(codec, cancellationToken).ConfigureAwait(false);
        try
        {
            LinkStreamDto[] sent =
            [
                // every nullable member absent, an empty row list
                new LinkStreamDto { Kind = "open", Rows = [] },
                // every member present, nested lists with an empty list inside
                new LinkStreamDto
                {
                    Kind = "add",
                    Id = _linkId,
                    Label = "work",
                    State = LinkState.Linked,
                    Entries =
                    [
                        new LinkEntryDto
                        {
                            Id = _linkId,
                            Label = "work",
                            State = LinkState.Revoked,
                        },
                    ],
                    Rows =
                    [
                        ["a", "b"],
                        [],
                    ],
                },
            ];
            var received = new List<LinkStreamDto>();
            await foreach (
                var message in new StreamsHubClient(connected.Client)
                    .StreamAsync(Requests(sent), cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                received.Add(message);
            }

            if (received.Count != sent.Length)
            {
                failures.Add($"{codec} duplex: {received.Count} messages, not {sent.Length}");
                return;
            }

            for (var i = 0; i < sent.Length; i++)
            {
                if (!Echoes(sent[i], received[i]))
                {
                    failures.Add($"{codec} duplex: message {i} is {received[i]}");
                }
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AServerStreamCarriesTheUnionAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(codec, cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = new LinkEntryDto
            {
                Id = _linkId,
                Label = "work",
                State = LinkState.Pending,
            };
            var received = new List<LinkEvent>();
            await foreach (
                var message in new StreamsHubClient(connected.Client)
                    .WatchAsync(entry, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                received.Add(message);
            }

            if (
                received.Count != 2
                || received[0] is not LinkAdded { Entry: var added }
                || received[1] is not LinkRemoved { Id: var removed }
                || added != entry
                || removed != _linkId
            )
            {
                failures.Add($"{codec} server stream: {string.Join(", ", received)}");
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool Echoes(LinkStreamDto sent, LinkStreamDto received) =>
        received.Kind == "echo:" + sent.Kind
        && received.Id == sent.Id
        && received.Label == sent.Label
        && received.State == sent.State
        && (
            sent.Entries is null
                ? received.Entries is null
                : received.Entries is not null && sent.Entries.SequenceEqual(received.Entries)
        )
        && sent.Rows.Count == received.Rows.Count
        && sent.Rows.Zip(received.Rows).All(pair => pair.First.SequenceEqual(pair.Second));

    private static async IAsyncEnumerable<LinkStreamDto> Requests(LinkStreamDto[] messages)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var message in messages)
        {
            yield return message;
        }
    }

    private static async Task<Connected> ConnectAsync(
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
        var connectors = new ConnectorsStub();
        var (catalog, handler, records) = LinksBindings.Bind(connectors, new HostStub());
#pragma warning disable CA2000 // Connected owns both and disposes them; the caller or the catch below calls DisposeAsync.
        var connected = new Connected(
            new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = LinksCatalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) => ValueTask.FromResult<string?>("user")
            ),
            new SessionServer(
                pair.Server,
                new SessionOptions(),
                new Tokens(),
                catalog,
                handler,
                records
            ),
            connectors
        );
#pragma warning restore CA2000
        try
        {
            connected.Server.Start();
            await connected.Client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connected.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return connected;
    }

    private sealed class Connected(
        SessionClient client,
        SessionServer server,
        ConnectorsStub connectors
    ) : IAsyncDisposable
    {
        internal SessionClient Client { get; } = client;

        internal SessionServer Server { get; } = server;

        internal ConnectorsStub Connectors { get; } = connectors;

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().ConfigureAwait(false);
            await Server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>"user" holds the role of the hub.</summary>
    private sealed class Tokens : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
                token == "user"
                    ? CredentialValidation.Accept(
                        new SessionPrincipal(
                            "account-owner",
                            "https://issuer.example",
                            ["User"],
                            now
                        ),
                        now.AddSeconds(300)
                    )
                    : CredentialValidation.Refused
            );
    }

    /// <summary>The stub of the connectors hub: echoes the grant and counts the calls that reached it.</summary>
    private sealed class ConnectorsStub : ConnectorsHub
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public override Task<ConnectorGrantDto> GrantAsync(
            ConnectorGrantDto request,
            OperationCall call,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(request);
        }
    }

    /// <summary>The stub of the host: echoes each message of the stream, and reports two events for a watch.</summary>
    private sealed class HostStub : StreamsHub
    {
        public override async IAsyncEnumerable<LinkStreamDto> StreamAsync(
            IAsyncEnumerable<LinkStreamDto> request,
            OperationCall call,
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var message in request.WithCancellation(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new LinkStreamDto
                {
                    Kind = "echo:" + message.Kind,
                    Id = message.Id,
                    Label = message.Label,
                    State = message.State,
                    Entries = message.Entries,
                    Rows = message.Rows,
                };
            }
        }

        public override async IAsyncEnumerable<LinkEvent> WatchAsync(
            LinkEntryDto request,
            OperationCall call,
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield return new LinkAdded { Entry = request };
            yield return new LinkRemoved { Id = request.Id };
        }
    }
}
