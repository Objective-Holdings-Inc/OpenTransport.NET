using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace Acme.Accounts;

/// <summary>
/// The first hub of a real application, run end to end on the generated output of the spec fixture
/// <c>conformance/catalog/duplex-hub.catalog.json</c>: a duplex call over the in-memory session transport with the
/// generated stub, the generated binding and the generated client. Typed code only, no reflection: the same file is
/// published with <c>PublishAot</c> by <c>tests/AotSmoke.DuplexHub</c> and compiled next to the generated output by the
/// generator tests.
/// </summary>
internal static class DuplexHubScenario
{
    private static readonly Guid _accountId = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

    /// <summary>The failures of the scenario, empty when every check held.</summary>
    internal static async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
        {
            await AUserDuplexCallAnswersEachMessageAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
            await ACallerWithoutTheRoleIsForbiddenAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
            await AListedProblemOfTheStubIsWrittenAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
        }

        return failures;
    }

    private static async Task AUserDuplexCallAnswersEachMessageAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(codec, "user", new HostStub(), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var received = new List<AccountStreamMessage>();
            var hub = new ConnectorsHubClient(connected.Client);
            await foreach (
                var message in hub.StreamAsync(Requests(), cancellationToken).ConfigureAwait(false)
            )
            {
                received.Add(message);
            }

            AccountStreamMessage[] expected =
            [
                new AccountSnapshot
                {
                    Accounts =
                    [
                        new AccountSummary
                        {
                            AgeMicroseconds = 1_500_000L,
                            Id = _accountId,
                            Kind = ConnectorKind.Calendar,
                            Label = "account-owner",
                            State = AccountState.Connected,
                        },
                    ],
                },
                new AccountAuthorize
                {
                    AccountId = _accountId,
                    AuthorizeUrl = "https://accounts.example/authorize/work",
                },
                new AccountRefused { AccountId = _accountId, Reason = "unknown account" },
            ];
            if (received.Count != expected.Length)
            {
                failures.Add(
                    $"{codec} user call: {received.Count} messages, not {expected.Length}"
                );
                return;
            }

            for (var i = 0; i < expected.Length; i++)
            {
                if (!Equals(expected[i], received[i]))
                {
                    failures.Add($"{codec} user call: message {i} is {received[i]}");
                }
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ACallerWithoutTheRoleIsForbiddenAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var stub = new HostStub();
        var connected = await ConnectAsync(codec, "guest", stub, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var problem = await OpenAndReadProblemAsync(connected.Client, cancellationToken)
                .ConfigureAwait(false);
            if (problem?.Status != 403)
            {
                failures.Add($"{codec} guest call: problem {problem?.Status.ToString() ?? "none"}");
            }

            if (stub.Calls != 0)
            {
                failures.Add($"{codec} guest call: the stub ran {stub.Calls} time(s)");
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task AListedProblemOfTheStubIsWrittenAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
        var connected = await ConnectAsync(
                codec,
                "user",
                new HostStub { Throw = ProblemCodes.Unauthenticated },
                cancellationToken
            )
            .ConfigureAwait(false);
        try
        {
            var problem = await OpenAndReadProblemAsync(connected.Client, cancellationToken)
                .ConfigureAwait(false);
            if (problem?.Status != 401)
            {
                failures.Add($"{codec} listed problem: {problem?.Status.ToString() ?? "none"}");
            }
        }
        finally
        {
            await connected.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<AccountStreamMessage> Requests()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return new AccountOpen();
        yield return new AccountConnect { Kind = ConnectorKind.Mail, Label = "work" };
        yield return new AccountRemove { AccountId = _accountId };
    }

    /// <summary>Opens the duplex call with the session client and reads the first frame of its stream, a PROBLEM.</summary>
    private static async Task<Problem?> OpenAndReadProblemAsync(
        SessionClient client,
        CancellationToken cancellationToken
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(AccountsCatalog.Op_Connectors_Stream, []), cancellationToken)
            .ConfigureAwait(false);

        // The caller has nothing to send: with END a stub that runs ends the call, so a missing PROBLEM is a failure, not a wait.
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, cancellationToken).ConfigureAwait(false);
        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        var read = FrameCodec.TryRead(
            raw.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        if (
            read != FrameReason.None
            || frame is not { Type: FrameType.Problem }
            || consumed != raw.Length
        )
        {
            return null;
        }

        return
            OpenTransport.Serialization.WireReason.None
            == ProtocolCodec.ReadProblem(client.Codec, frame.Payload.Span, out var problem)
            ? problem
            : null;
    }

    private static async Task<Connected> ConnectAsync(
        SessionCodecKind codec,
        string token,
        ConnectorsHub hub,
        CancellationToken cancellationToken
    )
    {
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, codec);
        var (catalog, handler, records) = AccountsBindings.Bind(hub);
#pragma warning disable CA2000 // Connected owns both and disposes them; the caller or the catch below calls DisposeAsync.
        var connected = new Connected(
            new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = AccountsCatalog.Version,
                    EnableAutoRefresh = false,
                },
                (_, _) => ValueTask.FromResult(token)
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

    /// <summary>"user" holds the role of the hub, "guest" holds none.</summary>
    private sealed class Tokens : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string? token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
                token switch
                {
                    "user" => Accept(["User"], now),
                    "guest" => Accept([], now),
                    _ => CredentialValidation.Refused,
                }
            );

        private static CredentialValidation Accept(string[] roles, DateTimeOffset now) =>
            CredentialValidation.Accept(
                new SessionPrincipal("account-owner", "https://issuer.example", roles, now),
                now.AddSeconds(300)
            );
    }

    /// <summary>The stub of the host: answers each request message of the caller with one message.</summary>
    private sealed class HostStub : ConnectorsHub
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        internal Problem? Throw { get; init; }

        public override async IAsyncEnumerable<AccountStreamMessage> StreamAsync(
            IAsyncEnumerable<AccountStreamMessage> request,
            OperationCall call,
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            _ = Interlocked.Increment(ref _calls);
            if (Throw is not null)
            {
                throw new ProblemException(Throw);
            }

            await foreach (
                var message in request.WithCancellation(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return message switch
                {
                    AccountOpen => new AccountSnapshot
                    {
                        Accounts =
                        [
                            new AccountSummary
                            {
                                AgeMicroseconds = 1_500_000L,
                                Id = _accountId,
                                Kind = ConnectorKind.Calendar,
                                Label = call.Principal.Subject,
                                State = AccountState.Connected,
                            },
                        ],
                    },
                    AccountConnect connect => new AccountAuthorize
                    {
                        AccountId = _accountId,
                        AuthorizeUrl = "https://accounts.example/authorize/" + connect.Label,
                    },
                    AccountRemove remove => new AccountRefused
                    {
                        AccountId = remove.AccountId,
                        Reason = "unknown account",
                    },
                    _ => throw new InvalidOperationException(message.GetType().Name),
                };
            }
        }
    }
}
