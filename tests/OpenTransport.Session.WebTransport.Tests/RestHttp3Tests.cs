// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OT-SES-824 over HTTP/3. It is here, and not with the other REST tests, because it opens a QUIC listener: the CI leg
/// without msquic leaves this project out.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class RestHttp3Tests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Test]
    public async Task OverHttp3AnEndedStreamIsAbortedAtTheDeadline()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Completed once the first message is written: the stream then has no write in flight.
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = RestHost.Start(new RestHostOptions(new Validator(), clock));
        await using var hostLifetime = host.ConfigureAwait(false);
        using var certificate = LoopbackCertificate.Create();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.UseQuic();
        builder.WebHost.UseKestrel(kestrel =>
            kestrel.Listen(
                IPAddress.Loopback,
                0,
                listen =>
                {
                    listen.Protocols = HttpProtocols.Http3;
                    listen.UseHttps(certificate);
                }
            )
        );
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        app.Use(
            (context, next) =>
            {
                context.Features.Set<IHttpRequestLifetimeFeature>(
                    new ObservedLifetime(
                        context.Features.GetRequiredFeature<IHttpRequestLifetimeFeature>(),
                        aborted
                    )
                );
                return next(context);
            }
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/watch",
                new OperationDescriptor("v1/watch", CallShape.ServerStream, [], ["member"]),
                (invocation, cancellationToken) =>
                {
                    invocation.CompleteServerStream(WatchAsync(written, cancellationToken));
                    return ValueTask.CompletedTask;
                }
            ),
            host
        );
        await app.StartAsync().ConfigureAwait(false);

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, presented, _, _) =>
                    presented?.GetCertHashString() == certificate.GetCertHashString(),
            },
        };
        using var client = new HttpClient(handler);
        var address = new Uri(
            app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First()
        );
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri($"https://127.0.0.1:{address.Port}/v1/watch")
        )
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "member");
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        await written.Task.WaitAsync(Patience).ConfigureAwait(false);
        var revoked = await host.RevokeBySubjectAsync("s1", "https://issuer.example")
            .ConfigureAwait(false);
        Expect.That(revoked == 1, "revoked " + revoked);
        var body = await response
            .Content.ReadAsByteArrayAsync()
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        Expect.That(
            Encoding.UTF8.GetString(body).Contains("unauthenticated", StringComparison.Ordinal),
            "no PROBLEM"
        );
        Expect.That(!aborted.Task.IsCompleted, "aborted before the deadline");
        clock.Advance(TimeSpan.FromSeconds(5));
        await aborted.Task.WaitAsync(Patience).ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WatchAsync(
        TaskCompletionSource written,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return "1"u8.ToArray();
        written.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    private sealed class Validator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal("s1", "https://issuer.example", ["member"], now),
                    now.AddMinutes(5)
                )
            );
    }

    private sealed class ObservedLifetime(
        IHttpRequestLifetimeFeature inner,
        TaskCompletionSource aborted
    ) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => inner.RequestAborted;
            set => inner.RequestAborted = value;
        }

        public void Abort()
        {
            inner.Abort();
            aborted.TrySetResult();
        }
    }
}
