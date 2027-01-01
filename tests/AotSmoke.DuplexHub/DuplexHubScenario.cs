// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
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

    /// <summary>
    /// The failures of a duplex call whose read throws while the request sequence is still open: the server answers
    /// the first message and then ends the call with a problem, so the read of the client raises it. The generated
    /// client must raise that problem unchanged, and must have cancelled and awaited its send of the request sequence
    /// before it does: the sequence is disposed by the time the caller sees the problem, and the client disposes
    /// without waiting for ever.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> RunReadFaultAsync(
        CancellationToken cancellationToken
    )
    {
        var failures = new List<string>();
        foreach (var codec in new[] { SessionCodecKind.MessagePack, SessionCodecKind.Json })
        {
            await AReadThatThrowsEndsTheSendAsync(codec, failures, cancellationToken)
                .ConfigureAwait(false);
        }

        return failures;
    }

    private static async Task AReadThatThrowsEndsTheSendAsync(
        SessionCodecKind codec,
        List<string> failures,
        CancellationToken cancellationToken
    )
    {
#pragma warning disable CA2000 // The finally below disposes it, bounded by a wait so a hang is a failure.
        var connected = await ConnectAsync(
                codec,
                "user",
                new HostStub { ThrowAfterFirstAnswer = ProblemCodes.Unauthenticated },
                cancellationToken
            )
            .ConfigureAwait(false);
#pragma warning restore CA2000
        try
        {
            var requests = new OpenRequests();
            var answers = 0;
            Problem? problem = null;
            try
            {
                await foreach (
                    var _ in new ConnectorsHubClient(connected.Client)
                        .StreamAsync(
                            requests.SequenceAsync(CancellationToken.None),
                            cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    answers++;
                }
            }
            catch (RemoteProblemException ex)
            {
                problem = ex.Problem;
            }

            if (answers != 1 || !IsProblem(problem, ProblemCodes.Unauthenticated))
            {
                failures.Add(
                    $"{codec} read fault: {answers} answer(s), problem {problem?.Status.ToString() ?? "none"}"
                );
            }

            // The call has raised its problem: the client has already awaited its send, so no wait is needed.
            if (!requests.Disposed.Task.IsCompleted)
            {
                failures.Add($"{codec} read fault: the request sequence is still being enumerated");
            }
        }
        finally
        {
            try
            {
                await connected
                    .DisposeAsync()
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                failures.Add($"{codec} read fault: the dispose of the client did not complete");
            }
        }
    }

    /// <summary>
    /// A request sequence of one message that then stays open until the call cancels it, the way a caller streaming
    /// from a live source does.
    /// </summary>
    private sealed class OpenRequests
    {
        internal TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async IAsyncEnumerable<AccountStreamMessage> SequenceAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            try
            {
                yield return new AccountOpen();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = Disposed.TrySetResult();
            }
        }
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
                    AuthorizeUrl = new Uri("https://accounts.example/authorize/work"),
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
            var problem = await CallAndCatchProblemAsync(connected.Client, cancellationToken)
                .ConfigureAwait(false);
            if (!IsProblem(problem, ProblemCodes.Forbidden))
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
            var problem = await CallAndCatchProblemAsync(connected.Client, cancellationToken)
                .ConfigureAwait(false);
            if (!IsProblem(problem, ProblemCodes.Unauthenticated))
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

    /// <summary>
    /// Calls the duplex operation through the generated client and returns the problem the client raises
    /// (<see cref="RemoteProblemException"/>), or null when the call raised nothing: a stub that runs ends the call, so a
    /// missing problem is a failure, not a wait.
    /// </summary>
    private static async Task<Problem?> CallAndCatchProblemAsync(
        SessionClient client,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await foreach (
                var _ in new ConnectorsHubClient(client)
                    .StreamAsync(Requests(), cancellationToken)
                    .ConfigureAwait(false)
            ) { }

            return null;
        }
        catch (RemoteProblemException ex)
        {
            return ex.Problem;
        }
    }

    private static bool IsProblem(Problem? problem, Problem expected) =>
        problem is not null
        && problem.Status == expected.Status
        && problem.Type == expected.Type
        && problem.Title == expected.Title
        && problem.Errors.Count == 0;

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
                (_, _) => ValueTask.FromResult<string?>(token)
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
            string token,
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

        /// <summary>Ends the call with this problem after the answer to the first message.</summary>
        internal Problem? ThrowAfterFirstAnswer { get; init; }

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
                                Label = call.Principal?.Subject ?? "anonymous",
                                State = AccountState.Connected,
                            },
                        ],
                    },
                    AccountConnect connect => new AccountAuthorize
                    {
                        AccountId = _accountId,
                        AuthorizeUrl = new Uri(
                            "https://accounts.example/authorize/" + connect.Label
                        ),
                    },
                    AccountRemove remove => new AccountRefused
                    {
                        AccountId = remove.AccountId,
                        Reason = "unknown account",
                    },
                    _ => throw new InvalidOperationException(message.GetType().Name),
                };
                if (ThrowAfterFirstAnswer is not null)
                {
                    throw new ProblemException(ThrowAfterFirstAnswer);
                }
            }
        }
    }
}
