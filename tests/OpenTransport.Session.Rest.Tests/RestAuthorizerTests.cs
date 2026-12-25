using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestAuthorizerTests
{
    private sealed class ScriptedAuthorizer(
        Func<SessionPrincipal?, OperationDescriptor, CancellationToken, ValueTask<bool>> decide
    ) : IOpenTransportAuthorizer
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        internal SessionPrincipal? LastPrincipal { get; private set; }

        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            LastPrincipal = principal;
            return decide(principal, operation, cancellationToken);
        }
    }

    [Test]
    public async Task CustomAuthorizerCanDenyWhenHoldsAnyWouldAllow()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId.ToString("D"), "member")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 403, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(authorizer.LastPrincipal is { Subject: "s1" }, "principal");
        Expect.That(host.Tracking.Gets == 0, "denied REST call ran the handler");
    }

    [Test]
    public async Task CustomAuthorizerCanDenyAnonymousOperation()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/welcome")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 403, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(authorizer.LastPrincipal is null, "expected null principal");
    }

    [Test]
    public async Task CustomAuthorizerCanExplicitlyAllowEmptyRoles()
    {
        var authorizer = new ScriptedAuthorizer(
            (principal, op, _) =>
                new ValueTask<bool>(principal is not null && op.Key == "v1/public/locked")
        );
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/locked", "member")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(host.Tracking.LockedCalls == 1, "handler did not run");
    }

    [Test]
    public async Task ThrowingAuthorizerFailsClosedWith500InternalError()
    {
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) => throw new InvalidOperationException("rest-authorizer-secret")
        );
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/items/get/" + Wires.ItemId.ToString("D"), "member")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 500, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "internal-error", problem.Title);
        Expect.That(problem.Detail is null, $"leaked detail {problem.Detail}");
        Expect.That(host.Tracking.Gets == 0, "faulted REST call ran the handler");
    }

    [Test]
    public async Task UnauthenticatedNonAnonymousOperationIs401WithoutCallingAuthorizer()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(true));
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(host.Client, "GET", "/v1/public/locked")
            .ConfigureAwait(false);

        Expect.That(answer.Status == 401, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "unauthenticated", problem.Title);
        Expect.That(authorizer.Calls == 0, $"authorizer ran {authorizer.Calls} times");
        Expect.That(host.Tracking.LockedCalls == 0, "handler ran");
    }

    [Test]
    public async Task CustomAuthorizerAndCallContextReceiveValidatorClaims()
    {
        var authorizer = new ScriptedAuthorizer(
            (principal, _, _) =>
                new ValueTask<bool>(
                    principal is not null
                        && principal.Claims.TryGetValue("groups", out var groups)
                        && groups.Count == 1
                        && groups[0] == "org:alpha"
                )
        );
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "GET",
                "/v1/items/get/" + Wires.ItemId.ToString("D"),
                "delegated"
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status == 200, "status " + answer.Status);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(
            host.Tracking.LastCallContext?.Claims["groups"][0] == "org:alpha",
            "CallContext.Claims did not expose validator claims"
        );
    }

    [Test]
    public async Task CustomAuthorizerDeniesWith403BeforeInvalidJsonBody()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items",
                "member",
                headers: new System.Collections.Generic.Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                },
                body: System.Text.Encoding.UTF8.GetBytes("{not-valid-json")
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status == 403, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(host.Tracking.Posts == 0, "denied invalid-JSON POST ran the handler");
    }

    [Test]
    public async Task CustomAuthorizerDeniesWith403BeforeOversizedBody()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var host = await RestHost
            .StartAsync(authorizer: authorizer)
            .ConfigureAwait(false);

        var oversized = new byte[SessionLimits.MessagePayload + 1];
        Array.Fill(oversized, (byte)'a');
        var answer = await RestHttp
            .SendAsync(
                host.Client,
                "POST",
                "/v1/items",
                "member",
                headers: new System.Collections.Generic.Dictionary<string, string>
                {
                    ["content-type"] = "application/json",
                },
                body: oversized
            )
            .ConfigureAwait(false);

        Expect.That(answer.Status == 403, "status " + answer.Status);
        var problem = RestHttp.ReadProblem(answer.Body);
        Expect.That(problem.Title == "forbidden", problem.Title);
        Expect.That(authorizer.Calls == 1, $"calls {authorizer.Calls}");
        Expect.That(host.Tracking.Posts == 0, "denied oversized POST ran the handler");
    }
}
