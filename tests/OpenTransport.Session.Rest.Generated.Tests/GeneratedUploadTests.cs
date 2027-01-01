// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Acme.Uploads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using OpenTransport.Session.Rest.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Generated.Tests;

// The generated REST binding (FilesRest, written by OpenTransport.Server.Generator from Catalog.cs) served by Kestrel
// on a loopback port, and called over HTTP. The bodies are built as raw bytes, so each form and each refusal is
// the one on the wire.
internal sealed class GeneratedUploadTests
{
    private const string Member = "member";

    [Test]
    public async Task RawFileReachesTheGeneratedHandler_OtSes815()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        using var response = await PostAsync(
                server.Client,
                "/v1/files/raw",
                Encoding.UTF8.GetBytes("hello"),
                "text/plain",
                "attachment; filename*=UTF-8''a.txt"
            )
            .ConfigureAwait(false);

        var receipt = await ReceiptAsync(response).ConfigureAwait(false);
        Expect.That(receipt.Total == 5 && receipt.Names == "a.txt", $"raw: {receipt}");
    }

    [Test]
    public async Task RawNonAsciiNameIsDecodedByTheGeneratedHandler_OtSes821()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        using var response = await PostAsync(
                server.Client,
                "/v1/files/raw",
                Encoding.UTF8.GetBytes("hello"),
                "text/plain",
                "attachment; filename*=UTF-8''%C3%A9t%C3%A9.txt"
            )
            .ConfigureAwait(false);

        var receipt = await ReceiptAsync(response).ConfigureAwait(false);
        Expect.That(receipt.Names == "été.txt", $"non-ASCII raw name: {receipt.Names}");
    }

    [Test]
    public async Task RawFileInAnotherMediaTypeIsRefused_OtSes815()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        using var response = await PostAsync(
                server.Client,
                "/v1/files/raw",
                Encoding.UTF8.GetBytes("<p>"),
                "text/html"
            )
            .ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"text/html: {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task RawFileOverMaxFileBytesIsTooLarge_OtSes815()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        using var response = await PostAsync(
                server.Client,
                "/v1/files/raw",
                new byte[2048],
                "text/plain"
            )
            .ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.RequestEntityTooLarge,
            $"2048 bytes over maxFileBytes 1024: {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task MultipartRequestAndFilesReachTheGeneratedHandler_OtSes816()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        var body = Multipart(
            (
                "Content-Disposition: form-data; name=\"request\"\r\nContent-Type: application/json",
                "{\"title\":\"Hello\"}"
            ),
            (
                "Content-Disposition: form-data; name=\"files\"; filename=\"a.txt\"\r\nContent-Type: text/plain",
                "abc"
            ),
            (
                "Content-Disposition: form-data; name=\"files\"; filename=\"b.txt\"\r\nContent-Type: text/plain",
                "wxyz"
            )
        );

        using var response = await PostAsync(
                server.Client,
                "/v1/files/multi",
                body,
                "multipart/form-data; boundary=b"
            )
            .ConfigureAwait(false);

        var receipt = await ReceiptAsync(response).ConfigureAwait(false);
        Expect.That(
            receipt.Total == 7 && receipt.Names == "Hello|a.txt,b.txt",
            $"multipart: {receipt.Total} {receipt.Names}"
        );
    }

    [Test]
    public async Task MultipartNonAsciiFileNameIsRawUtf8InTheQuotes_OtSes816()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        var body = Multipart(
            (
                "Content-Disposition: form-data; name=\"request\"\r\nContent-Type: application/json",
                "{\"title\":\"Hi\"}"
            ),
            (
                "Content-Disposition: form-data; name=\"files\"; filename=\"été.txt\"\r\nContent-Type: text/plain",
                "abc"
            )
        );

        using var response = await PostAsync(
                server.Client,
                "/v1/files/multi",
                body,
                "multipart/form-data; boundary=b"
            )
            .ConfigureAwait(false);

        var receipt = await ReceiptAsync(response).ConfigureAwait(false);
        Expect.That(receipt.Names == "Hi|été.txt", $"multipart non-ASCII: {receipt.Names}");
    }

    // The request part's filename is not a file and is not checked (a browser writes one for a Blob part).
    [Test]
    public async Task RequestPartFileNameIsIgnored_OtSes816()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        var body = Multipart(
            (
                "Content-Disposition: form-data; name=\"request\"; filename=\"a/b\"\r\nContent-Type: application/json",
                "{\"title\":\"Blob\"}"
            ),
            (
                "Content-Disposition: form-data; name=\"files\"; filename=\"a.txt\"\r\nContent-Type: text/plain",
                "abc"
            )
        );

        using var response = await PostAsync(
                server.Client,
                "/v1/files/multi",
                body,
                "multipart/form-data; boundary=b"
            )
            .ConfigureAwait(false);

        var receipt = await ReceiptAsync(response).ConfigureAwait(false);
        Expect.That(receipt.Names == "Blob|a.txt", $"request filename ignored: {receipt.Names}");
    }

    [Test]
    public async Task FilesBeforeTheRequestIsFileOrder_OtSes816()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        var body = Multipart(
            (
                "Content-Disposition: form-data; name=\"files\"; filename=\"a.txt\"\r\nContent-Type: text/plain",
                "abc"
            )
        );

        using var response = await PostAsync(
                server.Client,
                "/v1/files/multi",
                body,
                "multipart/form-data; boundary=b"
            )
            .ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"no request: {(int)response.StatusCode}"
        );
    }

    [Test]
    public async Task MultipartBodyToARawOperationIsUnsupportedMediaType_OtSes814()
    {
        await using var server = await GeneratedServer.StartAsync().ConfigureAwait(false);
        var body = Multipart(
            (
                "Content-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\nContent-Type: text/plain",
                "abc"
            )
        );

        using var response = await PostAsync(
                server.Client,
                "/v1/files/raw",
                body,
                "multipart/form-data; boundary=b"
            )
            .ConfigureAwait(false);

        Expect.That(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"multipart to raw: {(int)response.StatusCode}"
        );
    }

    private static byte[] Multipart(params (string Headers, string Body)[] parts)
    {
        var text = new StringBuilder();
        foreach (var (headers, body) in parts)
        {
            text.Append("--b\r\n").Append(headers).Append("\r\n\r\n").Append(body).Append("\r\n");
        }

        text.Append("--b--\r\n");
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string path,
        byte[] body,
        string contentType,
        string? contentDisposition = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Member);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (contentDisposition is not null)
        {
            request.Content.Headers.TryAddWithoutValidation(
                "Content-Disposition",
                contentDisposition
            );
        }

        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static async Task<(long Total, string Names)> ReceiptAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Expect.That(
            response.StatusCode == HttpStatusCode.OK,
            $"status {(int)response.StatusCode}: {text}"
        );
        using var json = JsonDocument.Parse(text);
        var total = json
            .RootElement.EnumerateObject()
            .Single(p => p.Name.Equals("total", StringComparison.OrdinalIgnoreCase))
            .Value.GetInt64();
        var names = json
            .RootElement.EnumerateObject()
            .Single(p => p.Name.Equals("names", StringComparison.OrdinalIgnoreCase))
            .Value.GetString()!;
        return (total, names);
    }

    private sealed class GeneratedServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private GeneratedServer(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        internal HttpClient Client { get; }

        internal static async Task<GeneratedServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddOpenTransportRest();
            builder.Services.AddCors(options =>
                options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example"))
            );
            builder.Services.AddScoped<RawUploadEndpoint>();
            builder.Services.AddScoped<MultiUploadEndpoint>();
            builder.WebHost.UseKestrel(kestrel =>
            {
                kestrel.Limits.ConfigureOpenTransportKestrelLimits();
                kestrel.Listen(
                    IPAddress.Loopback,
                    0,
                    listen => listen.Protocols = HttpProtocols.Http1
                );
            });
            var app = builder.Build();
            FilesRest.MapFilesRest(app, RestHost.Start(new RestHostOptions(new RestValidator())));
            await app.StartAsync().ConfigureAwait(false);
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();
            return new GeneratedServer(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
