// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.AGUI.Tests;

/// <summary>
/// A real <see cref="SessionServer"/> / <see cref="SessionClient"/> pair over
/// <see cref="MemoryDuplexPair"/> with the generated <c>AgentHubClient</c> for the session-only
/// AG-UI hub in <c>agent.catalog.json</c>.
/// </summary>
internal sealed class AGUISessionFixture : IAsyncDisposable
{
    private SessionClient? _client;
    private AgentHubClient? _hubClient;
    private AGUISessionTransport? _transport;

    private AGUISessionFixture(
        MemoryDuplexPair pair,
        AgentHubStub hub,
        IOperationCatalog catalog,
        IOperationHandler handler,
        IReadOnlyList<IRecordHub> records,
        ICredentialValidator validator
    )
    {
        Pair = pair;
        Hub = hub;
        Server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            validator,
            catalog,
            handler,
            records
        );
    }

    internal MemoryDuplexPair Pair { get; }

    internal SessionServer Server { get; }

    internal SessionClient Client =>
        _client ?? throw new InvalidOperationException("The session client is not attached.");

    internal AgentHubStub Hub { get; }

    internal AgentHubClient HubClient =>
        _hubClient ?? throw new InvalidOperationException("The hub client is not attached.");

    internal AGUISessionTransport Transport =>
        _transport ?? throw new InvalidOperationException("The transport is not attached.");

    internal static async Task<AGUISessionFixture> ConnectAsync(
        SessionTransportKind transport,
        SessionCodecKind codec,
        CancellationToken cancellationToken,
        AccessTokenProvider? tokens = null,
        ICredentialValidator? validator = null
    )
    {
        var pair = new MemoryDuplexPair(transport, codec);
        var hub = new AgentHubStub();
        var (catalog, handler, records) = AssistantBindings.Bind(hub);
        // Server is assigned to an instance field in the constructor (CA2000 ownership). Client is
        // attached next; DisposeAsync always runs on failure before the fixture is returned.
        var fixture = new AGUISessionFixture(
            pair,
            hub,
            catalog,
            handler,
            records,
            validator ?? new UserTokens()
        );
        try
        {
            fixture.AttachClient(tokens ?? ((_, _) => ValueTask.FromResult<string?>("user")));
            fixture.Server.Start();
            await fixture.Client.HandshakeAsync(cancellationToken).ConfigureAwait(false);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void AttachClient(AccessTokenProvider tokens)
    {
        if (_client is not null)
        {
            throw new InvalidOperationException("A session client is already attached.");
        }

        _client = new SessionClient(
            Pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = AssistantCatalog.Version,
                EnableAutoRefresh = false,
            },
            tokens
        );
        _hubClient = new AgentHubClient(_client);
        _transport = new AGUISessionTransport((input, ct) => _hubClient.RunAsync(input, ct));
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        await Server.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>"user" and "user-renewed" hold the hub role.</summary>
    internal sealed class UserTokens : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            if (token is "user" or "user-renewed")
            {
                return ValueTask.FromResult(
                    CredentialValidation.Accept(
                        new SessionPrincipal(
                            "account-owner",
                            "https://issuer.example",
                            ["User"],
                            now
                        ),
                        now.AddSeconds(300)
                    )
                );
            }

            return ValueTask.FromResult(CredentialValidation.Refused);
        }
    }
}

/// <summary>Generated <see cref="AgentHub"/> stub whose handler is set per test.</summary>
internal sealed class AgentHubStub : AgentHub
{
    internal Func<
        JsonNode,
        OperationCall,
        CancellationToken,
        IAsyncEnumerable<JsonNode>
    >? Handler { get; set; }

    internal CancellationToken LastHandlerToken { get; private set; }

    internal int HandlerStarts { get; private set; }

    public override IAsyncEnumerable<JsonNode> RunAsync(
        JsonNode request,
        OperationCall call,
        CancellationToken cancellationToken
    )
    {
        HandlerStarts++;
        LastHandlerToken = cancellationToken;
        var handler = Handler;
        if (handler is null)
        {
            throw new InvalidOperationException("The AG-UI hub stub has no handler.");
        }

        return handler(request, call, cancellationToken);
    }

    internal void UseAgent(
        Func<RunAgentInput, CancellationToken, IAsyncEnumerable<BaseEvent>> agent
    ) => Handler = (input, _, ct) => AGUISession.RunAsync(input, agent, ct);

    internal void UseRaw(Func<JsonNode, CancellationToken, IAsyncEnumerable<JsonNode>> emit) =>
        Handler = (input, _, ct) => emit(input, ct);
}
