using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Acme.Links.Contracts;
using OpenTransport.Session;

namespace Acme.Links;

/// <summary>
/// A hub whose DTOs are hand-written in a Contracts project (<c>tests/AotSmoke.ExistingTypes.Contracts</c>), run end to
/// end on the stubs that <c>opentransport-gen</c> wrote with <c>--types-namespace</c>: a duplex call of a flat record and a
/// server stream of a union, over the in-memory session transport, on both codecs. Typed code only, no reflection: the
/// same file is published with <c>PublishAot</c> by <c>tests/AotSmoke.ExistingTypes</c> and compiled next to the generated
/// output by the generator tests.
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
        }

        return failures;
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
        var (catalog, handler, records) = LinksBindings.Bind(new HostStub());
#pragma warning disable CA2000 // Connected owns both and disposes them; the caller or the catch below calls DisposeAsync.
        var connected = new Connected(
            new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = LinksCatalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) => ValueTask.FromResult("user")
            ),
            new SessionServer(
                pair.Server,
                new SessionOptions(),
                new Tokens(),
                catalog,
                handler,
                records
            )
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

    private sealed class Connected(SessionClient client, SessionServer server) : IAsyncDisposable
    {
        internal SessionClient Client { get; } = client;

        internal SessionServer Server { get; } = server;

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
