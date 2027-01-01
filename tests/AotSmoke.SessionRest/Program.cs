using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using OpenTransport.Session.Rest;

// Roots the REST binding for Native AOT. A null argument throws before a request is served.
// Mapping a real operation, the not-allowed and fallback routes, and Kestrel limits keeps
// those entry points in the binary. Overlapping routes and the reporting paths are then served on
// loopback ports the system picks. Exit 0 means every request was answered as expected.
var builder = WebApplication.CreateBuilder();
builder.Services.AddOpenTransportRest();
builder.WebHost.UseUrls("http://127.0.0.1:0");
var app = builder.Build();

try
{
    _ = app.MapOpenTransportRest(null!, null!);
    return 1;
}
catch (ArgumentNullException)
{
    // MapOpenTransportRest is in the binary.
}

try
{
    _ = app.MapOpenTransportNotAllowed(null!);
    return 1;
}
catch (ArgumentNullException)
{
    // MapOpenTransportNotAllowed is in the binary.
}

try
{
    IEndpointRouteBuilder? endpoints = null;
    _ = endpoints!.MapOpenTransportRestFallback();
    return 1;
}
catch (ArgumentNullException)
{
    // MapOpenTransportRestFallback is in the binary.
}

try
{
    KestrelServerLimits? limits = null;
    _ = limits!.ConfigureOpenTransportKestrelLimits();
    return 1;
}
catch (ArgumentNullException)
{
    // ConfigureOpenTransportKestrelLimits is in the binary.
}

try
{
    _ = new RestHostOptions(null!);
    return 1;
}
catch (ArgumentNullException)
{
    // RestHostOptions is in the binary.
}

var options = new RestHostOptions(new SmokeValidator())
{
    RateLimiter = new SmokeRateLimiter(),
    RequestTimeout = TimeSpan.FromSeconds(30),
    ConfigureEndpoint = static (_, endpoint) => endpoint.WithMetadata("smoke-host"),
    OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
    {
        ["v1/items/{id}"] = new RestOperationOptions
        {
            MessageLimit = 64 * 1024,
            RequestTimeout = Timeout.InfiniteTimeSpan,
            ConfigureEndpoint = static endpoint => endpoint.WithMetadata("smoke-op"),
        },
    },
};
var operation = new RestOperation(
    "GET",
    "v1/items/{id}",
    new OperationDescriptor(
        "v1/items/{id}",
        CallShape.Unary,
        [new ParameterSlot("id", SlotKind.Uuid)],
        ["member"],
        problems: [404]
    ),
    static (invocation, cancellationToken) =>
    {
        _ = cancellationToken;
        invocation.CompleteUnary("{}"u8.ToArray());
        return ValueTask.CompletedTask;
    }
);

// A literal POST path that overlaps the parameterized GET path above.
var publish = new RestOperation(
    "POST",
    "v1/items/publish",
    new OperationDescriptor("v1/items/publish", CallShape.Unary, [], ["member"]),
    static (invocation, cancellationToken) =>
    {
        _ = cancellationToken;
        invocation.CompleteUnary("{}"u8.ToArray());
        return ValueTask.CompletedTask;
    }
);

var host = RestHost.Start(options);
_ = app.MapOpenTransportRestOperations([operation, publish], host).WithMetadata("smoke-batch");
_ = app.MapOpenTransportNotAllowed("v1/items/client/{**opentransportClientChannel}", host);
_ = app.MapOpenTransportRestFallback();
_ = new KestrelServerLimits().ConfigureOpenTransportKestrelLimits();

await app.StartAsync().ConfigureAwait(false);
using (var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) })
{
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "member");

    using var body = new StringContent("{}");
    body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    using var post = await client
        .PostAsync(new Uri("v1/items/publish", UriKind.Relative), body)
        .ConfigureAwait(false);
    using var get = await client
        .GetAsync(new Uri("v1/items/0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b", UriKind.Relative))
        .ConfigureAwait(false);
    using var delete = await client
        .DeleteAsync(new Uri("v1/items/publish", UriKind.Relative))
        .ConfigureAwait(false);

    // Below the client channel: no placeholder route and no Allow.
    using var channel = await client
        .GetAsync(new Uri("v1/items/client/a/b", UriKind.Relative))
        .ConfigureAwait(false);

    using var foreign = new HttpRequestMessage(
        HttpMethod.Get,
        new Uri("v1/items/publish", UriKind.Relative)
    );
    foreign.Headers.Add("Origin", "https://elsewhere.example");
    using var refused = await client.SendAsync(foreign).ConfigureAwait(false);

    if (
        channel.StatusCode != HttpStatusCode.MethodNotAllowed
        || channel.Content.Headers.Allow.Count != 0
        || refused.Headers.Contains("Access-Control-Allow-Origin")
        || !refused.Headers.Vary.Contains("Origin")
    )
    {
        return 1;
    }

    if (
        post.StatusCode != HttpStatusCode.OK
        || get.StatusCode != HttpStatusCode.OK
        || delete.StatusCode != HttpStatusCode.MethodNotAllowed
        || string.Join(", ", delete.Content.Headers.Allow) != "GET, POST"
    )
    {
        return 1;
    }
}

await app.StopAsync().ConfigureAwait(false);

// One live round trip per reporting path, so the published binary runs the mapper, the
// WireEncodeException and every mapper-related RestLog event.
var live = WebApplication.CreateBuilder();
live.Services.AddOpenTransportRest();
live.WebHost.UseUrls("http://127.0.0.1:0");
using var probe = new CollapseProbe("OpenTransport.Session.Rest", 7);
live.Logging.AddProvider(probe);
var liveApp = live.Build();
var liveOptions = new RestHostOptions(new SmokeValidator()) { ExceptionMapper = new SmokeMapper() };
var faulting = RestHost.Start(liveOptions);
foreach (var (path, fault) in SmokeFaults.All)
{
    _ = liveApp.MapOpenTransportRest(
        new RestOperation(
            "GET",
            path,
            new OperationDescriptor(path, CallShape.Unary, [], null, problems: [409]),
            (_, _) => ValueTask.FromException(fault)
        ),
        faulting
    );
}

// The published binary ends a stream whose subject is revoked (OT-SES-824).
var watching = RestHost.Start(new RestHostOptions(new SmokeValidator()));
_ = liveApp.MapOpenTransportRest(
    new RestOperation(
        "GET",
        "v1/smoke/watch",
        new OperationDescriptor("v1/smoke/watch", CallShape.ServerStream, [], ["member"]),
        static (invocation, cancellationToken) =>
        {
            invocation.CompleteServerStream(SmokeStream.WaitAsync(cancellationToken));
            return ValueTask.CompletedTask;
        }
    ),
    watching
);

await liveApp.StartAsync().ConfigureAwait(false);
try
{
    using var client = new HttpClient { BaseAddress = new Uri(liveApp.Urls.First()) };
    foreach (var (path, fault) in SmokeFaults.All)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/" + path);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var expected = fault is ArgumentException ? 409 : 500;
        if ((int)response.StatusCode != expected)
        {
            return 1;
        }
    }

    using var watch = new HttpRequestMessage(HttpMethod.Get, "/v1/smoke/watch");
    watch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "member");
    using var watched = await client
        .SendAsync(watch, HttpCompletionOption.ResponseHeadersRead)
        .ConfigureAwait(false);
    if (
        watched.StatusCode != HttpStatusCode.OK
        || watching.CountBySubject("s1", "https://issuer.example") != 1
        || await watching.RevokeBySubjectAsync("s1", "https://issuer.example").ConfigureAwait(false)
            != 1
    )
    {
        return 1;
    }

    var ended = await watched.Content.ReadAsStringAsync().ConfigureAwait(false);
    if (!ended.Contains("unauthenticated", StringComparison.Ordinal))
    {
        return 1;
    }

    // And answers 503 once it is disposed.
    await watching.DisposeAsync().ConfigureAwait(false);
    using var late = new HttpRequestMessage(HttpMethod.Get, "/v1/smoke/watch");
    late.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "member");
    using var refused = await client.SendAsync(late).ConfigureAwait(false);
    if (refused.StatusCode != HttpStatusCode.ServiceUnavailable)
    {
        return 1;
    }
}
finally
{
    await liveApp.DisposeAsync().ConfigureAwait(false);
}

// The collapsed warning ran.
return probe.Seen ? 0 : 1;

file static class SmokeStream
{
    internal static async IAsyncEnumerable<ReadOnlyMemory<byte>> WaitAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return "1"u8.ToArray();
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }
}

file static class SmokeFaults
{
    internal static readonly (string Path, Exception Fault)[] All =
    [
        ("v1/smoke/mapped", new ArgumentException("mapped")),
        ("v1/smoke/collapsed", new InvalidOperationException("collapsed")),
        ("v1/smoke/mapper-failed", new NotSupportedException("mapper-failed")),
        ("v1/smoke/encode", new WireEncodeException(WireReason.NullNotAllowed)),
    ];
}

file sealed class SmokeMapper : IOpenTransportExceptionMapper
{
    public ValueTask<Problem?> MapAsync(
        Exception exception,
        CallContext context,
        CancellationToken cancellationToken
    )
    {
        _ = context;
        _ = cancellationToken;
        return exception switch
        {
            ArgumentException => new ValueTask<Problem?>(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            ),
            NotSupportedException => ValueTask.FromException<Problem?>(
                new InvalidOperationException("mapper")
            ),
            WireEncodeException => new ValueTask<Problem?>((Problem?)null),
            // An undeclared status: the collapsed case.
            _ => new ValueTask<Problem?>(
                new Problem(null, [], 408, "timeout", "https://app.example/problems/timeout")
            ),
        };
    }
}

file sealed class CollapseProbe(string category, int eventId) : ILoggerProvider
{
    internal int WatchedEventId { get; } = eventId;

    internal bool Seen { get; private set; }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName == category);

    public void Dispose() { }

    private sealed class Logger(CollapseProbe owner, bool watched) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (watched && logLevel == LogLevel.Warning && eventId.Id == owner.WatchedEventId)
            {
                owner.Seen = true;
            }
        }
    }
}

file sealed class SmokeValidator : ICredentialValidator
{
    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        _ = cancellationToken;
        return new ValueTask<CredentialValidation>(
            token == "member"
                ? CredentialValidation.Accept(
                    new SessionPrincipal("s1", "https://issuer.example", ["member"], now),
                    now.AddSeconds(300)
                )
                : CredentialValidation.Refused
        );
    }
}

file sealed class SmokeRateLimiter : IOpenTransportRateLimiter
{
    public ValueTask<bool> AllowAsync(
        CallRateLimitContext context,
        CancellationToken cancellationToken
    )
    {
        _ = context;
        _ = cancellationToken;
        return new ValueTask<bool>(true);
    }
}
