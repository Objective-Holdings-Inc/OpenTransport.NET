// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
// Adapted from Objective-Holdings-Inc/OpenTransport.Quic (commit 0a4dd5ab97eb84f02aad20295a5060f9a0bf8467),
// path tests/OpenTransport.WebTransport.Tests/UdpRelay.cs.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// A UDP relay between one client and a server on the loopback interface, so that a test can make
/// a peer go silent at the transport: with <see cref="DropClientPackets"/> set nothing the client
/// sends reaches the server (no acknowledgement, no reset, no close), while what the server sends
/// still reaches the client. The client connects to <see cref="EndPoint"/>.
/// </summary>
internal sealed class UdpRelay : IAsyncDisposable
{
    private readonly Socket _front = new(
        AddressFamily.InterNetwork,
        SocketType.Dgram,
        ProtocolType.Udp
    );
    private readonly Socket _back = new(
        AddressFamily.InterNetwork,
        SocketType.Dgram,
        ProtocolType.Udp
    );
    private readonly IPEndPoint _server;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _fromClient;
    private readonly Task _fromServer;
    private EndPoint? _client;
    private int _dropClientPackets;

    internal UdpRelay(IPEndPoint server)
    {
        _server = server;
        if (OperatingSystem.IsWindows())
        {
            // Windows reports the ICMP port-unreachable of a closed client port as a failed receive
            // on an unconnected UDP socket (SIO_UDP_CONNRESET, 0x9800000C): turn that off so the
            // relay does not fault when a client closes.
            byte[] off = [0, 0, 0, 0];
            _front.IOControl(unchecked((int)0x9800000C), off, null);
            _back.IOControl(unchecked((int)0x9800000C), off, null);
        }

        _front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _back.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_front.LocalEndPoint!;
        _fromClient = ForwardAsync(_front, _back, toServer: true);
        _fromServer = ForwardAsync(_back, _front, toServer: false);
    }

    /// <summary>The address the client connects to.</summary>
    internal IPEndPoint EndPoint { get; }

    /// <summary>When true, what the client sends is dropped.</summary>
    internal bool DropClientPackets
    {
        set => Volatile.Write(ref _dropClientPackets, value ? 1 : 0);
    }

    private async Task ForwardAsync(Socket from, Socket to, bool toServer)
    {
        var buffer = new byte[65536];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                var received = await from.ReceiveFromAsync(
                        buffer,
                        SocketFlags.None,
                        remote,
                        _stop.Token
                    )
                    .ConfigureAwait(false);
                if (toServer)
                {
                    Volatile.Write(ref _client, received.RemoteEndPoint);
                    if (Volatile.Read(ref _dropClientPackets) == 1)
                    {
                        continue;
                    }
                }

                var destination = toServer ? _server : Volatile.Read(ref _client);
                if (destination is not null)
                {
                    await to.SendToAsync(
                            buffer.AsMemory(0, received.ReceivedBytes),
                            SocketFlags.None,
                            destination,
                            _stop.Token
                        )
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The relay is disposed.
        }
        catch (Exception ex)
            when (ex is SocketException or ObjectDisposedException && _stop.IsCancellationRequested)
        {
            // The socket was closed under a receive.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _front.Dispose();
        _back.Dispose();
        await Task.WhenAll(_fromClient, _fromServer).ConfigureAwait(false);
        _stop.Dispose();
    }
}
