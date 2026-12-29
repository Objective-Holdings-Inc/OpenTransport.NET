// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Samples.Notes;
using OpenTransport.Session.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Two in-process loopback hosts and clients on port 0. Each client uses only the URI its host
/// reported. Tear-down of A leaves B working.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class IsolationTests
{
    [Test]
    public async Task TwoLoopbackHostsAndClientsRunWithoutConflict()
    {
        using var certificateA = LoopbackCertificate.Create();
        using var certificateB = LoopbackCertificate.Create();
        Expect.That(
            !HashesEqual(certificateA, certificateB),
            "the two hosts must mint distinct certificates"
        );
        ExpectNoProcessGlobalPfx();

        var time = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NotesTokens(time, TimeSpan.FromSeconds(300));
        var id = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

        await using var pairA = await Pair.StartAsync(certificateA, time, tokens, "A")
            .ConfigureAwait(false);
        await using var pairB = await Pair.StartAsync(certificateB, time, tokens, "B")
            .ConfigureAwait(false);

        ExpectBoundLoopback(pairA);
        ExpectBoundLoopback(pairB);
        Expect.That(pairA.Port != pairB.Port, $"hosts shared port {pairA.Port}");
        Expect.That(pairA.Address != pairB.Address, $"hosts shared address {pairA.Address}");

        var unaryA = await NotesClient
            .GetAsync(pairA.Client.Client, id, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var unaryB = await NotesClient
            .GetAsync(pairB.Client.Client, id, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(unaryA == id.ToString("D"), unaryA);
        Expect.That(unaryB == id.ToString("D"), unaryB);

        var recordA = await NotesClient
            .CreateAsync(pairA.Client.Client, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var recordB = await NotesClient
            .CreateAsync(pairB.Client.Client, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(recordA.Snapshot.Text == "draft", recordA.Snapshot.Text);
        Expect.That(recordB.Snapshot.Text == "draft", recordB.Snapshot.Text);

        await pairA.DisposeAsync().Bound().ConfigureAwait(false);

        var edited = await NotesClient
            .EditAsync(recordB, "still-up", CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(edited == "still-up", edited);
        Expect.That(pairB.Client.Client.CloseCode is null, "client B closed");
        Expect.That(pairB.Server.Server.CloseCode is null, "server B closed");
        Expect.That(pairB.Host.Listener.LocalEndPoint.Port == pairB.Port, "host B lost its port");
    }

    private static void ExpectBoundLoopback(Pair pair)
    {
        var endpoint = pair.Host.Listener.LocalEndPoint as IPEndPoint;
        Expect.That(endpoint is not null, "the host did not report an IPEndPoint");
        Expect.That(endpoint!.Port != 0, "the host bound port 0");
        Expect.That(
            IPAddress.Loopback.Equals(endpoint.Address)
                || IPAddress.IPv6Loopback.Equals(endpoint.Address),
            $"the host bound {endpoint.Address}"
        );
        Expect.That(pair.Address.IsAbsoluteUri, pair.Address.ToString());
        Expect.That(
            pair.Address.Port == endpoint.Port,
            $"client URI {pair.Address} does not use bound port {endpoint.Port}"
        );
        Expect.That(
            string.Equals(pair.Address.Host, endpoint.Address.ToString(), StringComparison.Ordinal)
                || string.Equals(
                    pair.Address.Host,
                    $"[{endpoint.Address}]",
                    StringComparison.Ordinal
                ),
            $"client URI {pair.Address} does not use bound host {endpoint.Address}"
        );
        Expect.That(
            pair.Address.AbsolutePath.TrimEnd('/') == "/" + NotesHost.Mount,
            pair.Address.AbsolutePath
        );
    }

    private static bool HashesEqual(X509Certificate2 left, X509Certificate2 right) =>
        Convert
            .ToHexString(SHA256.HashData(left.RawData))
            .Equals(Convert.ToHexString(SHA256.HashData(right.RawData)), StringComparison.Ordinal);

    private static void ExpectNoProcessGlobalPfx()
    {
        Expect.That(
            !File.Exists("/tmp/ot-loopback.pfx"),
            "a process-global loopback PFX was written"
        );
        Expect.That(
            !File.Exists(Path.Combine(Path.GetTempPath(), "ot-loopback.pfx")),
            "a well-known loopback PFX was written"
        );
    }

    private sealed class Pair : IAsyncDisposable
    {
        private int _disposed;

        private Pair(
            WebTransportSessionHost host,
            WebTransportClientSession client,
            WebTransportServerSession server,
            Uri address
        )
        {
            Host = host;
            Client = client;
            Server = server;
            Address = address;
            Port = ((IPEndPoint)host.Listener.LocalEndPoint).Port;
        }

        internal WebTransportSessionHost Host { get; }

        internal WebTransportClientSession Client { get; }

        internal WebTransportServerSession Server { get; }

        internal Uri Address { get; }

        internal int Port { get; }

        internal static async Task<Pair> StartAsync(
            X509Certificate2 certificate,
            TimeProvider time,
            NotesTokens tokens,
            string name
        )
        {
            WebTransportSessionHost? host = null;
            WebTransportClientSession? client = null;
            WebTransportServerSession? server = null;
            try
            {
                host = await NotesHost
                    .ListenAsync(certificate, time, null, [], CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                var endpoint = host.Listener.LocalEndPoint;
                Expect.That(
                    endpoint is IPEndPoint { Port: not 0 },
                    $"{name} bound a fixed or missing port: {endpoint}"
                );
                var address = SessionBaseAddress.Resolve(
                    NotesAddress.FromListener(endpoint, NotesHost.Mount)
                );
                var accept = AcceptOneAsync(host);
                client = await NotesClient
                    .ConnectAsync(
                        address,
                        SHA256.HashData(certificate.RawData),
                        time,
                        tokens.Provide,
                        CancellationToken.None
                    )
                    .Bound()
                    .ConfigureAwait(false);
                await client
                    .Client.HandshakeAsync(CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                server = await accept.Bound().ConfigureAwait(false);
                return new Pair(host, client, server, address);
            }
            catch
            {
                if (client is not null)
                {
                    await client.DisposeAsync().Bound().ConfigureAwait(false);
                }

                if (server is not null)
                {
                    await server.DisposeAsync().Bound().ConfigureAwait(false);
                }

                if (host is not null)
                {
                    var listener = host.Listener;
                    await host.DisposeAsync().Bound().ConfigureAwait(false);
                    await listener.DisposeAsync().Bound().ConfigureAwait(false);
                }

                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await Client.DisposeAsync().Within("client dispose").ConfigureAwait(false);
            await Server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
            var listener = Host.Listener;
            await Host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
        }

        private static async Task<WebTransportServerSession> AcceptOneAsync(
            WebTransportSessionHost host
        )
        {
            await foreach (var session in host.AcceptAsync().ConfigureAwait(false))
            {
                return session;
            }

            throw new InvalidOperationException("The host stopped before a session was accepted.");
        }
    }
}
