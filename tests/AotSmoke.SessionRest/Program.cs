using System;
using System.Linq;
using System.Net.Http;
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
// those entry points in the binary. Exit 0 means they were linked. The last section serves live requests.
var builder = WebApplication.CreateBuilder();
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
    _ = new RestHostOptions(["https://app.example"], null!);
    return 1;
}
catch (ArgumentNullException)
{
    // RestHostOptions is in the binary.
}

var options = new RestHostOptions(["https://app.example"], new SmokeValidator())
{
    RateLimiter = new SmokeRateLimiter(),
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
        invocation.CompleteUnary(ReadOnlyMemory<byte>.Empty);
        return ValueTask.CompletedTask;
    }
);

_ = app.MapOpenTransportRest(operation, options);
_ = app.MapOpenTransportNotAllowed("v1/items/client");
_ = app.MapOpenTransportRestFallback();
_ = new KestrelServerLimits().ConfigureOpenTransportKestrelLimits();

// One live round trip per reporting path, so the published binary runs the mapper, the
// WireEncodeException and every mapper-related RestLog event.
var live = WebApplication.CreateBuilder();
live.WebHost.UseUrls("http://127.0.0.1:0");
using var probe = new CollapseProbe("OpenTransport.Session.Rest", 7);
live.Logging.AddProvider(probe);
var liveApp = live.Build();
var liveOptions = new RestHostOptions([], new SmokeValidator())
{
    ExceptionMapper = new SmokeMapper(),
};
foreach (var (path, fault) in SmokeFaults.All)
{
    _ = liveApp.MapOpenTransportRest(
        new RestOperation(
            "GET",
            path,
            new OperationDescriptor(path, CallShape.Unary, [], null, problems: [409]),
            (_, _) => ValueTask.FromException(fault)
        ),
        liveOptions
    );
}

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
}
finally
{
    await liveApp.DisposeAsync().ConfigureAwait(false);
}

// The collapsed warning ran.
return probe.Seen ? 0 : 1;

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
        _ = token;
        _ = now;
        _ = cancellationToken;
        return new ValueTask<CredentialValidation>(CredentialValidation.Refused);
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
