// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// A local stand-in for the flat container of a NuGet source: answers <c>GET /{id}/index.json</c> from a function and
/// records every path it was asked for. The listener binds port 0 itself, so the operating system gives each server a
/// port of its own and parallel tests cannot collide.
/// </summary>
internal sealed class SourceServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, (int Status, string Body)> _answer;
    private readonly Task _loop;

    internal SourceServer(Func<string, (int Status, string Body)> answer)
    {
        _answer = answer;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = Task.Run(Serve);
    }

    internal string Url { get; }

    internal ConcurrentQueue<string> Requests { get; } = new();

    public void Dispose()
    {
        _listener.Stop();
        _loop.GetAwaiter().GetResult();
        _listener.Dispose();
    }

    private void Serve()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (SocketException)
            {
                return; // the listener was stopped by Dispose while this call waited
            }
            catch (InvalidOperationException)
            {
                return; // the listener was stopped by Dispose before this call
            }

            using (client)
            using (var stream = client.GetStream())
            {
                using var reader = new StreamReader(
                    stream,
                    Encoding.ASCII,
                    false,
                    1024,
                    leaveOpen: true
                );
                var request = reader.ReadLine() ?? "";
                while (!string.IsNullOrEmpty(reader.ReadLine()))
                {
                    // the headers are not needed
                }

                var path = request.Split(' ')[1];
                Requests.Enqueue(path);
                var (status, body) = _answer(path);
                var bytes = Encoding.UTF8.GetBytes(body);
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"
                );
                stream.Write(head);
                stream.Write(bytes);
            }
        }
    }
}
