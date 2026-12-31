// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class GeneratedRestExpiryTests
{
    [Test]
    public async Task GeneratedRestStreamEndsWhenItsSubjectIsRevoked()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Item
            {
                [DataMember]
                public required string Name { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Watch", "watch", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class WatchEndpoint
            {
                public async IAsyncEnumerable<Item> HandleAsync(Item request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
                {
                    yield return request;
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder.Services, null]);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var host = RestHost.Start(new RestHostOptions(new AllowUserValidator()));
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, host, false]);
        await app.StartAsync().ConfigureAwait(false);
        using var http = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/watch")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"name\":\"a\"}")),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
        Expect.That(response.StatusCode == HttpStatusCode.OK, "status " + response.StatusCode);
        Expect.That(host.CountBySubject("alice", "https://issuer.example") == 1, "count");
        var revoked = await host.RevokeBySubjectAsync("alice", "https://issuer.example")
            .ConfigureAwait(false);
        Expect.That(revoked == 1, "revoked " + revoked);

        var body = await response
            .Content.ReadAsByteArrayAsync()
            .WaitAsync(TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
        Expect.That(
            Encoding.UTF8.GetString(body).Contains("unauthenticated", StringComparison.Ordinal),
            "no PROBLEM"
        );
    }

    private sealed class AllowUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                token == "user-token"
                    ? CredentialValidation.Accept(
                        new SessionPrincipal("alice", "https://issuer.example", ["User"], now),
                        now.AddMinutes(30)
                    )
                    : CredentialValidation.Refused
            );
    }
}
