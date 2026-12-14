using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Samples.Notes;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The browser origins the Notes sample lets in (OT-SES-012). The library compares an <c>Origin</c> with its allow list
/// exactly, so the sample's <c>--allow-origin</c> adds exact strings and has no pattern: nothing but the one text a
/// browser sends matches, and a lookalike host, another port or another scheme does not.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class NotesOriginTests
{
    private static readonly string[] Allowed =
    [
        "http://localhost:51234",
        "https://127.0.0.1:44300",
        "http://[::1]:3000",
    ];

    private static readonly string[] Refused =
    [
        "http://localhost.evil.example:51234",
        "http://127.0.0.1.evil.example:44300",
        "http://localhost:51235",
        "https://localhost:51234",
        "http://localhost",
        "http://evil.example",
        "http://evil.example:51234",
        "http://[::1]:3001",
        "http://localhost:51234.evil.example",
        "HTTP://LOCALHOST:51234",
        "http://LOCALHOST:51234",
        "null",
        "http://evillocalhost:51234",
        "http://localhost:5123",
        "http://localhost:512345",
        "https://127.0.0.1:4430",
        "https://127.0.0.1:44300/",
        "http://localhost.:51234",
        "HTTPS://127.0.0.1:44300",
    ];

    [Test]
    public async Task TheDefaultAllowsOnlyTheSamplesOwnOrigin()
    {
        await using var host = await StartAsync([]).ConfigureAwait(false);
        Expect.That(await host.StatusAsync(NotesHost.Origin) == 200, "the sample's own origin");
        Expect.That(await host.StatusAsync(null) == 200, "no Origin is not refused for it");
        foreach (var origin in Allowed)
        {
            Expect.That(await host.StatusAsync(origin) == 403, $"{origin} without the flag");
        }
    }

    [Test]
    public async Task AnExactOriginOfTheFlagIsAllowedAndNothingElseIs()
    {
        await using var host = await StartAsync(Allowed).ConfigureAwait(false);
        foreach (var origin in Allowed)
        {
            Expect.That(await host.StatusAsync(origin) == 200, $"{origin} with the flag");
        }

        Expect.That(await host.StatusAsync(NotesHost.Origin) == 200, "the sample's own origin");
        foreach (var origin in Refused)
        {
            Expect.That(await host.StatusAsync(origin) == 403, $"{origin} with the flag");
        }
    }

    [Test]
    public void TheFlagTakesAnOriginAsABrowserSendsItAndRefusesEverythingElse()
    {
        string[] good =
        [
            .. Allowed,
            "https://app.example",
            "http://localhost:1",
            "http://localhost:65535",
            "http://localhost.:51234",
            "http://web_app:3000",
            "http://xn--mnchen-3ya.example:3000",
        ];
        foreach (var origin in good)
        {
            Expect.That(
                NotesArguments.TryReadOrigin(origin, out var problem),
                $"{origin}: {problem}"
            );
        }

        string?[] bad =
        [
            null,
            "",
            " ",
            "localhost:51234",
            "ftp://localhost:51234",
            "HTTP://localhost:51234",
            "http://LOCALHOST:51234",
            "http://localhost:51234/",
            "http://localhost:51234/path",
            "http://localhost:51234?query",
            "http://localhost:51234#fragment",
            "http://user@localhost:51234",
            "http://user:secret@localhost:51234",
            "http://",
            "http://:51234",
            "http://localhost:",
            "http://localhost:0",
            "http://@localhost:51234",
            "http://:@localhost:51234",
            "http://localhost:65536",
            "http://localhost:051234",
            "http://localhost:+1234",
            "http://localhost:12a4",
            "http://localhost:80",
            "https://localhost:443",
            "http://localhost :51234",
            "http://local host:51234",
            "http://localhost..example:51234",
            "http://.localhost:51234",
            "http://[::1:3000",
            "http://[::1]x:3000",
            "http://[::1%25eth0]:3000",
            "http://[::1/]:3000",
            "http://[1]:3000",
            "http://[::G]:3000",
            "http://localhost:51234 ",
            "http://127.1:3000",
            "http://[0:0:0:0:0:0:0:1]:3000",
            "http://[1:2]:3000",
            "http://0x7f.0.0.1:3000",
            "http://2130706433:3000",
            "http://\uff4cocalhost:51234",
            "http://m\u00fcnchen.example:3000",
            "http://localhost:51234\r\nx: y",
            "http://localhost:51234\0",
            "*",
            "null",
            "--allow-origin",
        ];
        foreach (var origin in bad)
        {
            Expect.That(
                !NotesArguments.TryReadOrigin(origin, out var problem) && problem is not null,
                $"'{origin}' was taken for an origin"
            );
        }

        // What is refused is not echoed: a value may hold a secret that was typed in the wrong place.
        Expect.That(
            !NotesArguments.TryReadOrigin("http://user:hunter2@localhost:51234", out var echoed)
                && !echoed.Contains("hunter2", StringComparison.Ordinal),
            "the problem repeats the value"
        );
        Expect.That(
            !NotesArguments.TryReadServe(
                ["--serve", "--allow-origin", "http://user:hunter2@localhost:51234"],
                out _,
                out var serveError
            ) && !serveError.Contains("hunter2", StringComparison.Ordinal),
            "the error of the arguments repeats the value"
        );
    }

    [Test]
    public void TheArgumentsOfServeAreReadWithAnyNumberOfOrigins()
    {
        Expect.That(
            NotesArguments.TryReadServe(["--serve"], out var none, out _) && none.Count == 0,
            "--serve alone"
        );
        Expect.That(
            NotesArguments.TryReadServe(
                [
                    "--serve",
                    "--allow-origin",
                    "http://localhost:51234",
                    "--allow-origin",
                    "https://127.0.0.1:44300",
                ],
                out var two,
                out _
            )
                && two.Count == 2
                && two[0] == "http://localhost:51234"
                && two[1] == "https://127.0.0.1:44300",
            "two origins, in the order given"
        );
        Expect.That(
            NotesArguments.TryReadServe(
                [
                    "--serve",
                    "--allow-origin",
                    "http://localhost:51234",
                    "--allow-origin",
                    "http://localhost:51234",
                ],
                out var repeated,
                out _
            )
                && repeated.Count == 1,
            "the same origin twice is listed once"
        );
        Expect.That(
            NotesArguments.TryReadServe(
                ["--serve", "--allow-origin", NotesHost.Origin],
                out var own,
                out _
            )
                && own.Count == 0,
            "the sample's own origin is not listed again"
        );
    }

    [Test]
    public void TheArgumentsOfServeRefuseWhatTheyDoNotUnderstand()
    {
        string[][] bad =
        [
            [],
            ["--allow-origin", "http://localhost:51234"],
            ["--serve", "--allow-origin"],
            ["--serve", "--allow-origin", ""],
            ["--serve", "--allow-origin", "HTTP://localhost:51234"],
            ["--serve", "--allow-origin", "http://localhost:51234/"],
            ["--serve", "--allow-origin", "--allow-origin"],
            ["--serve", "--allow-origin", "http://localhost:51234", "--allow-origin"],
            ["--serve", "http://localhost:51234"],
            ["--serve", "--allow-origins", "http://localhost:51234"],
            ["--serve", "--allow-origin=http://localhost:51234"],
            ["--serve", "--serve"],
            ["serve"],
        ];
        foreach (var args in bad)
        {
            Expect.That(
                !NotesArguments.TryReadServe(args, out _, out var error) && error is not null,
                $"[{string.Join(" ", args)}] was understood"
            );
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "OriginHost owns the certificate and disposes it; the catch disposes it when the listen fails."
    )]
    private static async Task<OriginHost> StartAsync(IReadOnlyList<string> extraOrigins)
    {
        var certificate = LoopbackCertificate.Create();
        try
        {
            var host = await NotesHost
                .ListenAsync(
                    certificate,
                    TimeProvider.System,
                    null,
                    extraOrigins,
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            return new OriginHost(certificate, host);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    /// <summary>A Notes host and what is needed to knock on it with an Origin of the test's choosing.</summary>
    private sealed class OriginHost(X509Certificate2 certificate, WebTransportSessionHost host)
        : IAsyncDisposable
    {
        private readonly byte[] _hash = SHA256.HashData(certificate.RawData);

        /// <summary>The status of a CONNECT to the mount, 200 for an accepted one.</summary>
        internal async Task<int> StatusAsync(string? origin)
        {
            var options = new WebTransportClientOptions();
            options.ServerCertificateHashes.Add(_hash);
            options.Protocols.Add(ProtocolTokens.MessagePack);
            if (origin is not null)
            {
                options.Headers.Add(new KeyValuePair<string, string>("origin", origin));
            }

            var target = new Uri(
                $"https://127.0.0.1:{host.Listener.LocalEndPoint.Port}/{NotesHost.Mount}"
            );
            try
            {
                var session = await WebTransportSession
                    .ConnectAsync(target, options)
                    .Bound()
                    .ConfigureAwait(false);
                await session.DisposeAsync().Bound().ConfigureAwait(false);
                return 200;
            }
            catch (WebTransportException ex)
            {
                return ex.StatusCode
                    ?? throw new InvalidOperationException(
                        $"CONNECT with Origin '{origin}' failed without a status: {ex.Message}",
                        ex
                    );
            }
        }

        public async ValueTask DisposeAsync()
        {
            var listener = host.Listener;
            await host.DisposeAsync().Within("host dispose").ConfigureAwait(false);
            await listener.DisposeAsync().Within("listener dispose").ConfigureAwait(false);
            certificate.Dispose();
        }
    }
}
