using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// <c>MapOpenTransportDocument</c> and <c>MapOpenTransportDocumentFile</c> load the JSON once, send a
/// SHA-256 ETag, and answer 304 for a matching <c>If-None-Match</c>.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class StaticDocumentTests
{
    [Test]
    public async Task MapOpenTransportDocumentSendsTheBytesASha256EtagAnd304()
    {
        const string json = "{\"openapi\":\"3.2.0\"}\n";
        var etag = StrongEtag(json);
        await using var host = await DocumentHost.StartAsync(app =>
            app.MapOpenTransportDocument("/openapi.json", json)
        );
        using var client = host.Client();

        using var first = await client
            .GetAsync(new Uri("/openapi.json", UriKind.Relative))
            .ConfigureAwait(false);
        Expect.That(first.StatusCode == HttpStatusCode.OK, "first " + (int)first.StatusCode);
        var body = await first.Content.ReadAsStringAsync().ConfigureAwait(false);
        Expect.That(body == json, body);
        Expect.That(first.Headers.ETag?.Tag == etag, "etag " + first.Headers.ETag?.Tag);
        Expect.That(
            first.Headers.CacheControl?.NoCache == true,
            "Cache-Control " + first.Headers.CacheControl
        );
        Expect.That(
            first.Content.Headers.ContentType?.ToString() == "application/json; charset=utf-8",
            first.Content.Headers.ContentType?.ToString() ?? "none"
        );

        using var matching = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri("/openapi.json", UriKind.Relative)
        );
        matching.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(etag));
        using var second = await client.SendAsync(matching).ConfigureAwait(false);
        Expect.That(
            second.StatusCode == HttpStatusCode.NotModified,
            "If-None-Match " + (int)second.StatusCode
        );
        Expect.That(second.Headers.ETag?.Tag == etag, "304 etag " + second.Headers.ETag?.Tag);
        Expect.That(
            second.Headers.CacheControl?.NoCache == true,
            "304 Cache-Control " + second.Headers.CacheControl
        );
        var empty = await second.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        Expect.That(empty.Length == 0, "304 had a body");

        using var star = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri("/openapi.json", UriKind.Relative)
        );
        star.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var starred = await client.SendAsync(star).ConfigureAwait(false);
        Expect.That(
            starred.StatusCode == HttpStatusCode.NotModified,
            "If-None-Match * " + (int)starred.StatusCode
        );
        Expect.That(
            starred.Headers.CacheControl?.NoCache == true,
            "304 * Cache-Control " + starred.Headers.CacheControl
        );

        using var other = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri("/openapi.json", UriKind.Relative)
        );
        other.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"deadbeef\""));
        using var miss = await client.SendAsync(other).ConfigureAwait(false);
        Expect.That(miss.StatusCode == HttpStatusCode.OK, "other etag " + (int)miss.StatusCode);
    }

    [Test]
    public async Task MapOpenTransportDocumentFileLoadsOnce()
    {
        var folder = LinkFreeFolder("ot-doc-");
        _ = Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "catalog.json");
            const string original = "{\"format\":\"1.0\"}\n";
            await File.WriteAllTextAsync(path, original).ConfigureAwait(false);
            await using var host = await DocumentHost.StartAsync(app =>
                app.MapOpenTransportDocumentFile("/catalog.json", path)
            );
            using var client = host.Client();
            await File.WriteAllTextAsync(path, "{\"format\":\"changed\"}\n").ConfigureAwait(false);

            using var response = await client
                .GetAsync(new Uri("/catalog.json", UriKind.Relative))
                .ConfigureAwait(false);
            Expect.That(
                response.StatusCode == HttpStatusCode.OK,
                "file " + (int)response.StatusCode
            );
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Expect.That(body == original, "loaded after map: " + body);
            Expect.That(
                response.Headers.ETag?.Tag == StrongEtag(original),
                "file etag " + response.Headers.ETag?.Tag
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void MapOpenTransportDocumentFileRefusesASymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = LinkFreeFolder("ot-doc-link-");
        _ = Directory.CreateDirectory(folder);
        try
        {
            var real = Path.Combine(folder, "real.json");
            File.WriteAllText(real, "{\"format\":\"1.0\"}\n");
            var link = Path.Combine(folder, "catalog.json");
            _ = File.CreateSymbolicLink(link, real);
            try
            {
                _ = WebApplication
                    .CreateBuilder(
                        new WebApplicationOptions
                        {
                            ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                            EnvironmentName = "Development",
                            ContentRootPath = AppContext.BaseDirectory,
                        }
                    )
                    .Build()
                    .MapOpenTransportDocumentFile("/catalog.json", link);
                Expect.That(false, "symlink was mapped");
            }
            catch (ArgumentException ex)
            {
                Expect.That(
                    ex.Message.Contains("symbolic link", StringComparison.Ordinal),
                    ex.Message
                );
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public async Task MapOpenTransportDocumentFileRefusesAFileInALinkedFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = LinkFreeFolder("ot-doc-folder-");
        _ = Directory.CreateDirectory(Path.Combine(folder, "real"));
        try
        {
            await File.WriteAllTextAsync(
                    Path.Combine(folder, "real", "catalog.json"),
                    "{\"format\":\"1.0\"}\n"
                )
                .ConfigureAwait(false);
            var link = Path.Combine(folder, "linked");
            _ = Directory.CreateSymbolicLink(link, Path.Combine(folder, "real"));
            await using var app = WebApplication
                .CreateBuilder(
                    new WebApplicationOptions
                    {
                        ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                        EnvironmentName = "Development",
                        ContentRootPath = AppContext.BaseDirectory,
                    }
                )
                .Build();
            var refused = "";
            try
            {
                _ = app.MapOpenTransportDocumentFile(
                    "/catalog.json",
                    Path.Combine(link, "catalog.json")
                );
            }
            catch (ArgumentException ex)
            {
                refused = ex.Message;
            }

            Expect.That(
                refused.Contains(
                    "is in a folder that is a symbolic link",
                    StringComparison.Ordinal
                ),
                "a file in a linked folder: " + refused
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A new folder name beside the test assembly. The system's temporary folder will not do: on macOS it lies under
    /// <c>/var</c>, which is a symbolic link, and a document under a linked folder is refused.
    /// </summary>
    private static string LinkFreeFolder(string prefix) =>
        Path.Combine(AppContext.BaseDirectory, prefix + Guid.NewGuid().ToString("N"));

    private static string StrongEtag(string json)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        return "\"" + hash + "\"";
    }
}

internal sealed class DocumentHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private DocumentHost(WebApplication app, Uri baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    internal Uri BaseAddress { get; }

    internal HttpClient Client() => new() { BaseAddress = BaseAddress };

    internal static async Task<DocumentHost> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                EnvironmentName = "Development",
                ContentRootPath = AppContext.BaseDirectory,
            }
        );
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        map(app);
        await app.StartAsync().ConfigureAwait(false);
        var url = app.Urls.First();
        return new DocumentHost(app, new Uri(url));
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync().ConfigureAwait(false);
}
