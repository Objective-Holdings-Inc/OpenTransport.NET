using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// <see cref="WebTransportSessionConnector.ConnectAsync"/> forwards client certificates and QUIC receive windows
/// without mutating the caller's <see cref="WebTransportClientOptions"/>.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class ConnectorOptionsTests
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    private const int InvalidReceiveWindow = 1_000;

    [Test]
    [Arguments("https://[fe80::1%eth0]:1/desk", "zone identifier")]
    [Arguments("https://[fe80::1%3]:1/desk", "zone identifier")]
    [Arguments("https://[fe80::1%25eth0]:1/desk", "zone identifier")]
    [Arguments("https://[fe80::1%25]:1/desk", "zone identifier")]
    [Arguments("https://[fe80::1%]:1/desk", "zone identifier")]
    [Arguments("http://[::1%25lo]:1/desk", "zone identifier")]
    [Arguments("ws://[::1%25lo]:1/desk", "zone identifier")]
    [Arguments("wss://[::1%25lo]:1/desk", "zone identifier")]
    [Arguments("https://\uff10.0.0.0:1/desk", "wildcard address")]
    [Arguments("https://[::ffff:0.0.0.0]:1/desk", "wildcard address")]
    [Arguments("https://a\u2100b.example:1/desk", "no IDN form")]
    [Arguments("https://-\u00e9.example:1/desk", "no IDN form")]
    public async Task ConnectAsync_RefusesAHostItCannotConnectTo(string url, string reason)
    {
        InvalidOperationException? refused = null;
        try
        {
            await using var client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri(url),
                    new WebTransportClientOptions(),
                    DefaultClientOptions(),
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            refused = error;
        }

        Expect.That(
            refused?.Message.Contains(reason, StringComparison.Ordinal) == true,
            $"the refusal was: {refused?.Message}"
        );
    }

    [Test]
    public async Task ConnectAsync_RefusesPublicKeyOnlyClientCertificateBeforeConnecting()
    {
        using var full = CreateClientCertificate();
        using var publicOnly = X509CertificateLoader.LoadCertificate(full.RawData);
        Expect.That(!publicOnly.HasPrivateKey, "expected a public-key-only certificate");

        var transport = new WebTransportClientOptions();
        transport.ClientCertificates.Add(publicOnly);

        WebTransportClientSession? client = null;
        ArgumentException? thrown = null;
        try
        {
            client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri("https://127.0.0.1:1/desk"),
                    transport,
                    DefaultClientOptions(),
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .Within("refused client certificate")
                .ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            thrown = ex;
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            }
        }

        Expect.That(
            thrown is not null && thrown.GetType() == typeof(ArgumentException),
            $"expected ArgumentException, got {thrown?.GetType().Name ?? "none"}"
        );
        Expect.That(
            transport.ClientCertificates.Count == 1
                && ReferenceEquals(transport.ClientCertificates[0], publicOnly),
            "source ClientCertificates was modified"
        );
    }

    [Test]
    public async Task ConnectAsync_LoopbackMutualTlsExposesClientRemoteCertificate()
    {
        using var clientCertificate = CreateClientCertificate();
        var expectedHash = SHA256.HashData(clientCertificate.RawData);
        var callbackCount = 0;

        await using var loop = await Loopback
            .StartAsync(tuneListener: listener =>
            {
                listener.ClientCertificateRequired = true;
                listener.ClientCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    Interlocked.Increment(ref callbackCount);
                    if (certificate is null)
                    {
                        return false;
                    }

                    var actualHash = SHA256.HashData(certificate.GetRawCertData());
                    return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
                };
            })
            .ConfigureAwait(false);

        WebTransportClientOptions? callerOptions = null;
        await using var connected = await loop.OpenAsync(transport =>
            {
                callerOptions = transport;
                transport.ClientCertificates.Add(clientCertificate);
            })
            .ConfigureAwait(false);

        Expect.That(
            Volatile.Read(ref callbackCount) > 0,
            "client certificate callback did not run"
        );
        Expect.That(
            callerOptions is not null
                && callerOptions.ClientCertificates.Count == 1
                && ReferenceEquals(callerOptions.ClientCertificates[0], clientCertificate),
            "source ClientCertificates was modified"
        );

        using var remote = connected.Server.Session.RemoteCertificate;
        Expect.That(remote is not null, "server RemoteCertificate was null");
        var remoteHash = SHA256.HashData(remote!.GetRawCertData());
        Expect.That(
            CryptographicOperations.FixedTimeEquals(remoteHash, expectedHash),
            "server RemoteCertificate hash did not match the client certificate"
        );
    }

    [Test]
    public async Task ConnectAsync_RefusesNonPowerOfTwoConnectionReceiveWindow()
    {
        var transport = new WebTransportClientOptions
        {
            ConnectionReceiveWindow = InvalidReceiveWindow,
        };
        await ExpectInvalidReceiveWindowAsync(transport, "ConnectionReceiveWindow")
            .ConfigureAwait(false);
    }

    [Test]
    public async Task ConnectAsync_RefusesNonPowerOfTwoStreamReceiveWindow()
    {
        var transport = new WebTransportClientOptions
        {
            StreamReceiveWindow = InvalidReceiveWindow,
        };
        await ExpectInvalidReceiveWindowAsync(transport, "StreamReceiveWindow")
            .ConfigureAwait(false);
    }

    [Test]
    public void CopyOptions_CopiesAllClientOptionsAndIsolatesCollections()
    {
        using var clientCertificate = CreateClientCertificate();
        using var publicOnly = X509CertificateLoader.LoadCertificate(clientCertificate.RawData);
        using var extraCertificate = CreateClientCertificate();
        var serverHash = SHA256.HashData(clientCertificate.RawData);
        RemoteCertificateValidationCallback validationCallback = static (_, _, _, errors) =>
            errors == SslPolicyErrors.None;
        IReadOnlyList<WebTransportDraft> drafts = [WebTransportDraft.Draft13];
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var source = new WebTransportClientOptions
        {
            RemoteCertificateValidationCallback = validationCallback,
            IdleTimeout = TimeSpan.FromSeconds(5),
            KeepAliveInterval = TimeSpan.FromSeconds(99),
            ReceivedDatagramQueueCapacity = 2_048,
            ReceivedDatagramQueueMaxBytes = 2 * 1024 * 1024,
            MaxIncomingStreams = 200,
            MaxPendingIncomingStreams = 50,
            MaxStreamsPerSession = 150,
            MaxConnectionMemory = 16 * 1024 * 1024,
            SettingsTimeout = TimeSpan.FromSeconds(15),
            StreamPrefaceTimeout = TimeSpan.FromSeconds(16),
            BufferedStreamTimeout = TimeSpan.FromSeconds(17),
            CapsuleReadTimeout = TimeSpan.FromSeconds(18),
            Drafts = drafts,
            ConnectionReceiveWindow = 1 << 20,
            StreamReceiveWindow = 1 << 17,
            TimeProvider = time,
        };
        source.ServerCertificateHashes.Add(serverHash);
        source.ClientCertificates.Add(clientCertificate);
        source.ClientCertificates.Add(publicOnly);
        source.Headers.Add(new KeyValuePair<string, string>("origin", "https://app.example"));
        source.Protocols.Add(ProtocolTokens.MessagePack);

        var sessionOptions = new SessionClientOptions
        {
            CatalogVersion = "2.1",
            EnableAutoRefresh = false,
            IdleTimeout = TimeSpan.FromSeconds(45),
            KeepAliveInterval = TimeSpan.FromSeconds(7),
        };

        var copy = WebTransportSessionConnector.CopyOptions(
            source,
            [ProtocolTokens.MessagePack],
            sessionOptions
        );

        Expect.That(!ReferenceEquals(copy, source), "CopyOptions returned the source instance");
        Expect.That(
            ReferenceEquals(copy.RemoteCertificateValidationCallback, validationCallback),
            "RemoteCertificateValidationCallback was not copied"
        );
        Expect.That(
            copy.IdleTimeout == sessionOptions.IdleTimeout,
            $"IdleTimeout was {copy.IdleTimeout}"
        );
        Expect.That(
            copy.KeepAliveInterval == sessionOptions.KeepAliveInterval,
            $"KeepAliveInterval was {copy.KeepAliveInterval}"
        );
        Expect.That(
            copy.ReceivedDatagramQueueCapacity == 2_048,
            $"ReceivedDatagramQueueCapacity was {copy.ReceivedDatagramQueueCapacity}"
        );
        Expect.That(
            copy.ReceivedDatagramQueueMaxBytes == 2 * 1024 * 1024,
            $"ReceivedDatagramQueueMaxBytes was {copy.ReceivedDatagramQueueMaxBytes}"
        );
        Expect.That(
            copy.MaxIncomingStreams == 200,
            $"MaxIncomingStreams was {copy.MaxIncomingStreams}"
        );
        Expect.That(
            copy.MaxPendingIncomingStreams == 50,
            $"MaxPendingIncomingStreams was {copy.MaxPendingIncomingStreams}"
        );
        Expect.That(
            copy.MaxStreamsPerSession == 150,
            $"MaxStreamsPerSession was {copy.MaxStreamsPerSession}"
        );
        Expect.That(
            copy.MaxConnectionMemory == 16 * 1024 * 1024,
            $"MaxConnectionMemory was {copy.MaxConnectionMemory}"
        );
        Expect.That(
            copy.SettingsTimeout == TimeSpan.FromSeconds(15),
            $"SettingsTimeout was {copy.SettingsTimeout}"
        );
        Expect.That(
            copy.StreamPrefaceTimeout == TimeSpan.FromSeconds(16),
            $"StreamPrefaceTimeout was {copy.StreamPrefaceTimeout}"
        );
        Expect.That(
            copy.BufferedStreamTimeout == TimeSpan.FromSeconds(17),
            $"BufferedStreamTimeout was {copy.BufferedStreamTimeout}"
        );
        Expect.That(
            copy.CapsuleReadTimeout == TimeSpan.FromSeconds(18),
            $"CapsuleReadTimeout was {copy.CapsuleReadTimeout}"
        );
        Expect.That(ReferenceEquals(copy.Drafts, drafts), "Drafts was not copied");
        Expect.That(
            copy.ConnectionReceiveWindow == 1 << 20,
            $"ConnectionReceiveWindow was {copy.ConnectionReceiveWindow}"
        );
        Expect.That(
            copy.StreamReceiveWindow == 1 << 17,
            $"StreamReceiveWindow was {copy.StreamReceiveWindow}"
        );
        Expect.That(ReferenceEquals(copy.TimeProvider, time), "TimeProvider was not copied");

        Expect.That(
            !ReferenceEquals(copy.ServerCertificateHashes, source.ServerCertificateHashes)
                && copy.ServerCertificateHashes.Count == 1
                && ReferenceEquals(copy.ServerCertificateHashes[0], serverHash),
            "ServerCertificateHashes was not copied into a distinct list"
        );
        Expect.That(
            !ReferenceEquals(copy.ClientCertificates, source.ClientCertificates)
                && copy.ClientCertificates.Count == 2
                && ReferenceEquals(copy.ClientCertificates[0], clientCertificate)
                && ReferenceEquals(copy.ClientCertificates[1], publicOnly),
            "ClientCertificates was not copied in full into a distinct collection"
        );
        Expect.That(
            !ReferenceEquals(copy.Headers, source.Headers)
                && copy.Headers.Count == 1
                && string.Equals(copy.Headers[0].Key, "origin", StringComparison.Ordinal)
                && string.Equals(
                    copy.Headers[0].Value,
                    "https://app.example",
                    StringComparison.Ordinal
                ),
            "Headers was not copied into a distinct list"
        );
        Expect.That(
            !ReferenceEquals(copy.Protocols, source.Protocols)
                && copy.Protocols.Count == 1
                && string.Equals(
                    copy.Protocols[0],
                    ProtocolTokens.MessagePack,
                    StringComparison.Ordinal
                ),
            "Protocols was not copied into a distinct list"
        );

        copy.ServerCertificateHashes.Clear();
        copy.ClientCertificates.Add(extraCertificate);
        copy.Headers.Clear();
        copy.Protocols.Clear();

        Expect.That(source.ServerCertificateHashes.Count == 1, "source hashes mutated");
        Expect.That(
            source.ClientCertificates.Count == 2
                && ReferenceEquals(source.ClientCertificates[0], clientCertificate)
                && ReferenceEquals(source.ClientCertificates[1], publicOnly),
            "source ClientCertificates mutated"
        );
        Expect.That(source.Headers.Count == 1, "source headers mutated");
        Expect.That(source.Protocols.Count == 1, "source protocols mutated");
    }

    private static async Task ExpectInvalidReceiveWindowAsync(
        WebTransportClientOptions transport,
        string expectedParamName
    )
    {
        WebTransportClientSession? client = null;
        ArgumentOutOfRangeException? thrown = null;
        try
        {
            client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri("https://127.0.0.1:1/desk"),
                    transport,
                    DefaultClientOptions(),
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .Within($"refused {expectedParamName}")
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            thrown = ex;
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            }
        }

        Expect.That(
            thrown is not null,
            $"expected ArgumentOutOfRangeException for {expectedParamName}"
        );
        Expect.That(
            string.Equals(thrown!.ParamName, expectedParamName, StringComparison.Ordinal),
            $"expected ParamName '{expectedParamName}', got '{thrown.ParamName ?? "null"}'"
        );
    }

    [Test]
    [Arguments(0)]
    [Arguments(30_001)]
    public async Task ConnectAsync_RefusesOutOfRangeHandshakeTimeoutBeforeConnecting(
        int milliseconds
    )
    {
        ArgumentOutOfRangeException? refused = null;
        try
        {
            await using var client = await WebTransportSessionConnector
                .ConnectAsync(
                    new Uri("https://127.0.0.1:1/desk"),
                    new WebTransportClientOptions(),
                    new SessionClientOptions
                    {
                        CatalogVersion = "2.1",
                        EnableAutoRefresh = false,
                        HandshakeTimeout = TimeSpan.FromMilliseconds(milliseconds),
                    },
                    tokens: null,
                    [ProtocolTokens.MessagePack],
                    new CancellationToken(canceled: true)
                )
                .ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refused = ex;
        }

        Expect.That(
            refused is { ParamName: nameof(SessionClientOptions.HandshakeTimeout) },
            $"expected ArgumentOutOfRangeException(HandshakeTimeout), got {refused}"
        );
    }

    [Test]
    public async Task OpenControlStreamAsync_StalledOpenClosesHandshakeTimeoutAndFailsAtOnce()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var establishedAt = time.GetTimestamp();
        time.Advance(TimeSpan.FromSeconds(1));
        var closedCode = (SessionCloseCode?)null;
        var closeHeld = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var streamPending = new TaskCompletionSource<FakeAsyncStream>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var opening = WebTransportSessionConnector
            .OpenControlStreamAsync(
                _ => new ValueTask<FakeAsyncStream>(streamPending.Task),
                async (code, _) =>
                {
                    closedCode = code;
                    await closeHeld.Task.ConfigureAwait(false);
                },
                time,
                TimeSpan.FromSeconds(4),
                establishedAt,
                CancellationToken.None
            )
            .AsTask();

        time.Advance(TimeSpan.FromMilliseconds(2999));
        Expect.That(!opening.IsCompleted, "timed out before remaining budget elapsed");
        time.Advance(TimeSpan.FromMilliseconds(1));

        HandshakeFailedException? thrown = null;
        try
        {
            await using var stream = await opening
                .Within("stalled control-stream open")
                .ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"expected HandshakeTimeout, got {thrown}"
        );
        Expect.That(
            closedCode == SessionCloseCode.HandshakeTimeout,
            $"expected close code HandshakeTimeout, got {closedCode}"
        );
        closeHeld.TrySetResult();
        await using var late = new FakeAsyncStream();
        streamPending.TrySetResult(late);
        await late.Disposed.Task.Within("late stream disposed").ConfigureAwait(false);
    }

    [Test]
    public async Task OpenClientAfterConnectAsync_StalledControlStreamFailsWithoutAwaitingDispose()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var establishedAt = time.GetTimestamp();
        time.Advance(TimeSpan.FromSeconds(1));
        var closedCode = (SessionCloseCode?)null;
        var closeHeld = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var disposeHeld = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var disposeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var streamPending = new TaskCompletionSource<FakeAsyncStream>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var session = new object();

        var opening = WebTransportSessionConnector
            .OpenClientAfterConnectAsync(
                session,
                _ => new ValueTask<FakeAsyncStream>(streamPending.Task),
                async (code, _) =>
                {
                    closedCode = code;
                    await closeHeld.Task.ConfigureAwait(false);
                },
                static (_, _, stream) => stream,
                async _ =>
                {
                    disposeEntered.TrySetResult();
                    await disposeHeld.Task.ConfigureAwait(false);
                },
                ProtocolTokens.MessagePack,
                time,
                TimeSpan.FromSeconds(4),
                establishedAt,
                [ProtocolTokens.MessagePack],
                CancellationToken.None
            )
            .AsTask();

        time.Advance(TimeSpan.FromMilliseconds(2999));
        Expect.That(!opening.IsCompleted, "timed out before remaining budget elapsed");
        time.Advance(TimeSpan.FromMilliseconds(1));

        HandshakeFailedException? thrown = null;
        try
        {
            _ = await opening.Within("stalled connect open").ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"expected HandshakeTimeout, got {thrown}"
        );
        Expect.That(
            closedCode == SessionCloseCode.HandshakeTimeout,
            $"expected close code HandshakeTimeout, got {closedCode}"
        );
        Expect.That(
            !disposeEntered.Task.IsCompleted,
            "dispose ran before the observed close finished"
        );

        closeHeld.TrySetResult();
        await disposeEntered.Task.Within("dispose entered").ConfigureAwait(false);
        disposeHeld.TrySetResult();
        await using var late = new FakeAsyncStream();
        streamPending.TrySetResult(late);
        await late.Disposed.Task.Within("late stream disposed").ConfigureAwait(false);
    }

    private sealed class FakeAsyncStream : IAsyncDisposable
    {
        internal TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static SessionClientOptions DefaultClientOptions() =>
        new() { CatalogVersion = "2.1", EnableAutoRefresh = false };

    private static X509Certificate2 CreateClientCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var distinguished = new X500DistinguishedNameBuilder();
        distinguished.AddCommonName("client.test");
        var request = new CertificateRequest(distinguished.Build(), key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("client.test");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false)
        );
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid(ClientAuthenticationOid)], critical: false)
        );
        using var issued = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        var pfx = issued.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(
            pfx,
            ReadOnlySpan<char>.Empty,
            X509KeyStorageFlags.Exportable
        );
    }
}
