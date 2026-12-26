using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OpenTransport.Session;
using OpenTransport.Session.Rest;

// Roots the REST binding for Native AOT. A null argument throws before a request is served.
// Mapping a real operation, the not-allowed and fallback routes, and Kestrel limits keeps
// those entry points in the binary. Exit 0 means they were linked. No live HTTP round-trip.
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
    RequestTimeout = TimeSpan.FromSeconds(30),
    ConfigureEndpoint = static (_, endpoint) => endpoint.WithMetadata("smoke-host"),
    OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
    {
        ["v1/items/{id}"] = new RestOperationOptions
        {
            ClientStreamLimit = 1024 * 1024,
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
        invocation.CompleteUnary(ReadOnlyMemory<byte>.Empty);
        return ValueTask.CompletedTask;
    }
);

_ = app.MapOpenTransportRest(operation, options);
_ = app.MapOpenTransportRestOperations([operation], options).WithMetadata("smoke-batch");
_ = app.MapOpenTransportNotAllowed("v1/items/client");
_ = app.MapOpenTransportRestFallback();
_ = new KestrelServerLimits().ConfigureOpenTransportKestrelLimits();
return 0;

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
