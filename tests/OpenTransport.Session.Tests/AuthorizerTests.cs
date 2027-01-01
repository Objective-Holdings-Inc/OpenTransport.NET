using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ScriptedAuthorizer(
    Func<SessionPrincipal?, OperationDescriptor, CancellationToken, ValueTask<bool>> decide
) : IOpenTransportAuthorizer
{
    private int _calls;

    internal int Calls => Volatile.Read(ref _calls);

    internal SessionPrincipal? LastPrincipal { get; private set; }

    internal OperationDescriptor? LastOperation { get; private set; }

    public ValueTask<bool> AuthorizeAsync(
        SessionPrincipal? principal,
        OperationDescriptor operation,
        CancellationToken cancellationToken
    )
    {
        Interlocked.Increment(ref _calls);
        LastPrincipal = principal;
        LastOperation = operation;
        return decide(principal, operation, cancellationToken);
    }
}

internal sealed class AuthorizerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    [Test]
    public async Task CustomAuthorizerCanDenyWhenHoldsAnyWouldAllow()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);

        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
        Expect.That(
            authorizer.LastPrincipal is { Subject: "s1" },
            $"principal {authorizer.LastPrincipal?.Subject ?? "null"}"
        );
        Expect.That(
            authorizer.LastOperation?.Key == "v1/items/get/{id}",
            $"operation {authorizer.LastOperation?.Key ?? "null"}"
        );
        Expect.That(harness.Handler.EnteredCount == 0, "denied OPEN ran the handler");
        Expect.That(harness.Server.CloseCode is null, "denied OPEN closed the session");
    }

    [Test]
    public async Task CustomAuthorizerCanDenyAnonymousOperation()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(false));
        await using var harness = SessionHarness.StartReady(
            allowAnonymous: true,
            authorizer: authorizer
        );
        await harness.HandshakeAsync(null).ConfigureAwait(false);

        var stream = await harness.OpenOperationAsync("v1/public/welcome").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);

        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
        Expect.That(authorizer.LastPrincipal is null, "expected null principal");
        Expect.That(harness.Handler.EnteredCount == 0, "denied anonymous OPEN ran the handler");
    }

    [Test]
    public async Task CustomAuthorizerCanExplicitlyAllowWhenHoldsAnyWouldDeny()
    {
        var authorizer = new ScriptedAuthorizer(
            (principal, operation, _) =>
                new ValueTask<bool>(principal is not null && operation.Key == "v1/public/locked")
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var stream = await harness.OpenOperationAsync("v1/public/locked").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);

        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
        Expect.That(harness.Handler.EnteredCount == 1, $"entered {harness.Handler.EnteredCount}");
    }

    [Test]
    public async Task ThrowingAuthorizerFailsClosedWith500InternalError()
    {
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) => throw new InvalidOperationException("authorizer-secret-detail")
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);

        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(
            body.Status == 500 && body.Title == "internal-error",
            $"{body.Status} {body.Title}"
        );
        Expect.That(body.Detail is null, $"leaked detail {body.Detail}");
        Expect.That(harness.Handler.EnteredCount == 0, "faulted OPEN ran the handler");
        Expect.That(harness.Server.CloseCode is null, "faulted OPEN closed the session");
    }

    [Test]
    public async Task UnauthenticatedNonAnonymousOperationIs401WithoutCallingAuthorizer()
    {
        var authorizer = new ScriptedAuthorizer((_, _, _) => new ValueTask<bool>(true));
        await using var harness = SessionHarness.StartReady(
            allowAnonymous: true,
            authorizer: authorizer
        );
        await harness.HandshakeAsync(null).ConfigureAwait(false);

        var get = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(get).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(get).WaitAsync(Bound).ConfigureAwait(false);

        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(
            body.Status == 401 && body.Title == "unauthenticated",
            $"{body.Status} {body.Title}"
        );
        Expect.That(authorizer.Calls == 0, $"authorizer ran {authorizer.Calls} times");
        Expect.That(harness.Handler.EnteredCount == 0, "unauthenticated OPEN ran the handler");
    }

    [Test]
    public async Task CustomAuthorizerRevokesLongLivedStreamOnRefresh()
    {
        var allow = 1;
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) => new ValueTask<bool>(Volatile.Read(ref allow) == 1)
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        Volatile.Write(ref allow, 0);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
        harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
    }

    [Test]
    public async Task ThrowingAuthorizerOnRefreshResetsStreamInternalError()
    {
        var fault = 0;
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
                Volatile.Read(ref fault) == 1
                    ? throw new InvalidOperationException("rejudge-secret-detail")
                    : new ValueTask<bool>(true)
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        Volatile.Write(ref fault, 1);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

        var reset = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(reset is null, $"expected no PROBLEM frame, got {reset?.Type}");
        await harness
            .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
    }

    [Test]
    public async Task DefaultAuthorizerMatchesHoldsAny()
    {
        var member = new SessionPrincipal("s1", "https://issuer.example", ["member"], null);
        var memberOp = new OperationDescriptor(
            "v1/items/get/{id}",
            CallShape.Unary,
            [],
            ["member"]
        );
        var adminOp = new OperationDescriptor("v1/admin/run", CallShape.Unary, [], ["admin"]);
        var emptyOp = new OperationDescriptor("v1/public/locked", CallShape.Unary, [], []);
        var anonymousOp = new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null);

        var authorizer = DefaultOpenTransportAuthorizer.Instance;
        Expect.That(
            await authorizer
                .AuthorizeAsync(member, memberOp, CancellationToken.None)
                .ConfigureAwait(false),
            "member should hold member"
        );
        Expect.That(
            !await authorizer
                .AuthorizeAsync(member, adminOp, CancellationToken.None)
                .ConfigureAwait(false),
            "member should not hold admin"
        );
        Expect.That(
            !await authorizer
                .AuthorizeAsync(member, emptyOp, CancellationToken.None)
                .ConfigureAwait(false),
            "empty roles must deny all"
        );
        Expect.That(
            !await authorizer
                .AuthorizeAsync(null, memberOp, CancellationToken.None)
                .ConfigureAwait(false),
            "null principal must deny non-anonymous"
        );
        Expect.That(
            await authorizer
                .AuthorizeAsync(null, anonymousOp, CancellationToken.None)
                .ConfigureAwait(false),
            "anonymous op allows null principal"
        );
        Expect.That(
            await authorizer
                .AuthorizeAsync(member, anonymousOp, CancellationToken.None)
                .ConfigureAwait(false),
            "anonymous op allows authenticated principal"
        );
    }

    [Test]
    public void SessionOptionsValidateRejectsNullAuthorizer()
    {
        var options = new SessionOptions { Authorizer = null! };
        Expect.Throws<ArgumentNullException>(options.Validate);
    }

    [Test]
    public void PrincipalClaimsAreDefensivelyCopiedAndExposedOnCallContext()
    {
        var groups = new List<string> { "org:alpha", "group:writers" };
        var source = new Dictionary<string, IReadOnlyList<string>> { ["groups"] = groups };
        var principal = new SessionPrincipal(
            "s1",
            "https://issuer.example",
            ["member"],
            null,
            source
        );

        groups.Add("group:admins");
        source["org_id"] = ["other"];

        Expect.That(principal.Claims.Count == 1, $"claims count {principal.Claims.Count}");
        Expect.That(
            principal.Claims["groups"].Count == 2
                && principal.Claims["groups"][0] == "org:alpha"
                && principal.Claims["groups"][1] == "group:writers",
            "principal claims followed caller mutation"
        );
        Expect.That(!principal.Claims.ContainsKey("GROUPS"), "claims lookup must be ordinal");

        var authed = new CallContext(
            "v1/items/get/{id}",
            principal,
            CallTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        Expect.That(
            authed.Claims.TryGetValue("groups", out var seen) && seen.Count == 2,
            "CallContext.Claims did not expose principal claims"
        );

        var anonymous = new CallContext(
            "v1/public/welcome",
            null,
            CallTransportKind.Rest,
            SessionCodecKind.Json
        );
        Expect.That(anonymous.Claims.Count == 0, "anonymous CallContext.Claims must be empty");
    }

    [Test]
    public async Task CustomAuthorizerReceivesPrincipalClaimsFromValidator()
    {
        var validator = new ClaimsValidator(["org:alpha"]);
        var authorizer = new ScriptedAuthorizer(
            (principal, _, _) =>
                new ValueTask<bool>(
                    principal is not null
                        && principal.Claims.TryGetValue("groups", out var groups)
                        && groups.Count == 1
                        && groups[0] == "org:alpha"
                )
        );
        await using var harness = SessionHarness.StartReady(
            validator: validator,
            authorizer: authorizer
        );
        await harness.HandshakeAsync("delegated").ConfigureAwait(false);

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(authorizer.Calls == 1, $"authorizer calls {authorizer.Calls}");
        Expect.That(
            authorizer.LastPrincipal?.Claims["groups"][0] == "org:alpha",
            "authorizer did not receive claims"
        );
    }

    [Test]
    public async Task AuthorizerOutlastingRejudgeDeadlineResetsStreamInternalError()
    {
        var hang = 0;
        var rejudgeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                if (Volatile.Read(ref hang) == 1)
                {
                    rejudgeEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(
            authorizer: authorizer,
            rejudgeDeadline: TimeSpan.FromSeconds(5)
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        try
        {
            var stream = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                )
                .ConfigureAwait(false);
            await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

            Volatile.Write(ref hang, 1);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

            await rejudgeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(6));

            var reset = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(reset is null, $"expected no PROBLEM frame, got {reset?.Type}");
            await harness
                .WaitPeerResetAsync(stream, StreamResetCode.InternalError)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(harness.Server.CloseCode is null, "re-judge deadline closed the session");
        }
        finally
        {
            release.TrySetResult(false);
            harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
        }
    }

    [Test]
    [Arguments("deny", 403)]
    [Arguments("throw", 500)]
    public async Task RefreshStoredDuringPendingOpenRechecksAndEndsDuplex(string mode, int status)
    {
        var calls = 0;
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    return mode == "throw"
                        ? throw new InvalidOperationException("duplex-recheck-secret")
                        : new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                )
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            var problem = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == status, $"{body.Status} {body.Title}");
            Expect.That(body.Detail is null, $"leaked detail {body.Detail}");
            Expect.That(harness.Handler.EnteredCount == 0, "re-checked duplex ran the handler");
            Expect.That(harness.Server.CloseCode is null, "re-checked duplex closed the session");
        }
        finally
        {
            joinRelease.TrySetResult();
        }
    }

    [Test]
    [Arguments("deny", 403)]
    [Arguments("throw", 500)]
    public async Task RefreshStoredDuringPendingOpenRechecksAndEndsRecordHub(
        string mode,
        int status
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        var calls = 0;
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    return mode == "throw"
                        ? throw new InvalidOperationException("record-recheck-secret")
                        : new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var create = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            var problem = await harness
                .ReadStreamAsync(create)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == status, $"{body.Status} {body.Title}");
            Expect.That(body.Detail is null, $"leaked detail {body.Detail}");
            Expect.That(!hub.OpenEntered.Task.IsCompleted, "re-checked record hub ran OpenAsync");
            Expect.That(harness.Server.CloseCode is null, "re-checked record closed the session");
        }
        finally
        {
            joinRelease.TrySetResult();
        }
    }

    [Test]
    [Arguments("deny", 403)]
    [Arguments("throw", 500)]
    public async Task RefreshStoredDuringPendingOpenRechecksAndEndsClientChannel(
        string mode,
        int status
    )
    {
        var calls = 0;
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    return mode == "throw"
                        ? throw new InvalidOperationException("channel-recheck-secret")
                        : new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var channel = await harness
                .OpenOperationAsync("v1/alerts/client")
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            var problem = await harness
                .ReadStreamAsync(channel)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == status, $"{body.Status} {body.Title}");
            Expect.That(body.Detail is null, $"leaked detail {body.Detail}");
            Expect.That(harness.Server.CloseCode is null, "re-checked channel closed the session");
        }
        finally
        {
            joinRelease.TrySetResult();
        }
    }

    [Test]
    [Arguments("deny", 403)]
    [Arguments("throw", 500)]
    public async Task CreatedRecordVersionRecheckEnforcesCustomAuthorizer(string mode, int status)
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        var afterRefresh = 0;
        var authorizer = new ScriptedAuthorizer(
            (_, operation, _) =>
            {
                if (operation.Key == BoardHub.Key && Volatile.Read(ref afterRefresh) == 1)
                {
                    return mode == "throw"
                        ? throw new InvalidOperationException("create-recheck-secret")
                        : new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer
        );
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeLiveFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var create = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        await hub.OpenEntered!.Task.WaitAsync(Bound).ConfigureAwait(false);

        _ = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.LiveCount == 2).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Bound).ConfigureAwait(false);

        Volatile.Write(ref afterRefresh, 1);
        hub.OpenGate.SetResult();

        var problem = await harness.ReadStreamAsync(create).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == status, $"{body.Status} {body.Title}");
        Expect.That(body.Detail is null, $"leaked detail {body.Detail}");
        Expect.That(harness.Server.CloseCode is null, "create re-check closed the session");
    }

    [Test]
    public async Task CreatedRecordVersionRecheckOutlastingRejudgeDeadlineResetsStreamInternalError()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        var afterRefresh = 0;
        var recheckEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, operation, _) =>
            {
                if (operation.Key == BoardHub.Key && Volatile.Read(ref afterRefresh) == 1)
                {
                    recheckEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer,
            rejudgeDeadline: TimeSpan.FromSeconds(5)
        );
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeLiveFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        try
        {
            var create = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            await hub.OpenEntered!.Task.WaitAsync(Bound).ConfigureAwait(false);

            _ = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
            await WaitUntilAsync(() => harness.Server.LiveCount == 2).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            await rejudged.Task.WaitAsync(Bound).ConfigureAwait(false);

            Volatile.Write(ref afterRefresh, 1);
            hub.OpenGate.SetResult();

            await recheckEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(6));

            var reset = await harness
                .ReadStreamAsync(create)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(reset is null, $"expected no PROBLEM frame, got {reset?.Type}");
            await harness
                .WaitPeerResetAsync(create, StreamResetCode.InternalError)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(harness.Server.CloseCode is null, "create deadline closed the session");
        }
        finally
        {
            release.TrySetResult(false);
        }
    }

    [Test]
    public void PrincipalClaimsRejectsEmptyKeyNullListAndNullValue()
    {
        var emptyKey = new Dictionary<string, IReadOnlyList<string>> { [""] = ["value"] };
        Expect.Throws<ArgumentException>(() =>
            _ = new SessionPrincipal("s1", "https://issuer.example", ["member"], null, emptyKey)
        );

        var nullList = new Dictionary<string, IReadOnlyList<string>> { ["groups"] = null! };
        Expect.Throws<ArgumentException>(() =>
            _ = new SessionPrincipal("s1", "https://issuer.example", ["member"], null, nullList)
        );

        var nullElement = new Dictionary<string, IReadOnlyList<string>>
        {
            ["groups"] = ["ok", null!],
        };
        Expect.Throws<ArgumentException>(() =>
            _ = new SessionPrincipal("s1", "https://issuer.example", ["member"], null, nullElement)
        );
    }

    [Test]
    public async Task SessionEndingWhileInitialAuthorizerPendingDoesNotRunHandler()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, ct) =>
            {
                ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                return new ValueTask<bool>(release.Task);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        harness.Time.Advance(TimeSpan.FromMinutes(10));
        await cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
        release.TrySetResult(true);

        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        await AssertNoFrameAsync(stream).ConfigureAwait(false);
        Expect.That(
            harness.Handler.EnteredCount == 0,
            $"handler ran {harness.Handler.EnteredCount} times"
        );
    }

    [Test]
    public async Task SessionEndingWhileRejoinAuthorizerPendingDoesNotRunRecordHub()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        var calls = 0;
        var rejoinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    ct.Register(() => cancelled.TrySetResult());
                    rejoinEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer
        );
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var create = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            await rejoinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMinutes(10));
            await cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
            release.TrySetResult(true);

            await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
            await AssertNoFrameAsync(create).ConfigureAwait(false);
            Expect.That(!hub.OpenEntered.Task.IsCompleted, "record hub OpenAsync ran");
        }
        finally
        {
            joinRelease.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    public async Task SessionEndingWhileClientChannelRejoinAuthorizerPendingDoesNotWriteFrame()
    {
        var calls = 0;
        var rejoinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    ct.Register(() => cancelled.TrySetResult());
                    rejoinEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var channel = await harness
                .OpenOperationAsync("v1/alerts/client")
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            await rejoinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMinutes(10));
            await cancelled.Task.WaitAsync(Bound).ConfigureAwait(false);
            release.TrySetResult(true);

            await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
            await AssertNoFrameAsync(channel).ConfigureAwait(false);
            Expect.That(harness.Server.LiveCount == 0, $"live count {harness.Server.LiveCount}");
        }
        finally
        {
            joinRelease.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    [Arguments("allow")]
    [Arguments("deny")]
    [Arguments("throw")]
    public async Task SessionClosingWithLiveTokenWhileInitialAuthorizerPendingStopsSilently(
        string mode
    )
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                entered.TrySetResult();
                return new ValueTask<bool>(release.Task);
            }
        );
        var holdClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var closeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        harness.HoldServerClose = holdClose;
        harness.ServerCloseEntered = closeEntered;
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        try
        {
            var stream = await harness.OpenGetAsync().ConfigureAwait(false);
            await harness.WriteEndAsync(stream).ConfigureAwait(false);
            await entered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromMinutes(10));
            await closeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            ReleaseOutcome(release, mode, "initial-closing-secret");
            await AssertNoFrameAsync(stream).ConfigureAwait(false);
            Expect.That(
                harness.Handler.EnteredCount == 0,
                $"handler ran {harness.Handler.EnteredCount} times"
            );
        }
        finally
        {
            holdClose.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    [Arguments("allow")]
    [Arguments("deny")]
    [Arguments("throw")]
    public async Task SessionClosingWithLiveTokenWhileClientChannelRejoinPendingStopsSilently(
        string mode
    )
    {
        var calls = 0;
        var rejoinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    rejoinEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        var holdClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var closeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        harness.HoldServerClose = holdClose;
        harness.ServerCloseEntered = closeEntered;
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var channel = await harness
                .OpenOperationAsync("v1/alerts/client")
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            joinRelease.TrySetResult();

            await rejoinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMinutes(10));
            await closeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            ReleaseOutcome(release, mode, "channel-closing-secret");
            await AssertNoFrameAsync(channel).ConfigureAwait(false);
            Expect.That(harness.Server.LiveCount == 0, $"live count {harness.Server.LiveCount}");
        }
        finally
        {
            joinRelease.TrySetResult();
            holdClose.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    [Arguments("allow")]
    [Arguments("deny")]
    [Arguments("throw")]
    [Arguments("deadline")]
    public async Task SessionClosingWithLiveTokenWhileCreatedRecordRecheckPendingStopsSilently(
        string mode
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack)
        {
            OpenGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            OpenEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ),
        };
        var afterRefresh = 0;
        var recheckEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, operation, _) =>
            {
                if (operation.Key == BoardHub.Key && Volatile.Read(ref afterRefresh) == 1)
                {
                    recheckEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        var holdClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var closeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer,
            rejudgeDeadline: TimeSpan.FromSeconds(5)
        );
        harness.HoldServerClose = holdClose;
        harness.ServerCloseEntered = closeEntered;
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeLiveFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        try
        {
            var create = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            await hub.OpenEntered!.Task.WaitAsync(Bound).ConfigureAwait(false);

            _ = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
            await WaitUntilAsync(() => harness.Server.LiveCount == 2).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            await rejudged.Task.WaitAsync(Bound).ConfigureAwait(false);

            Volatile.Write(ref afterRefresh, 1);
            hub.OpenGate.SetResult();

            await recheckEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            var marked = harness.Server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER);
            Expect.That(marked, "expected session to be marked closing");

            if (mode == "deadline")
            {
                harness.Time.Advance(TimeSpan.FromSeconds(6));
            }
            else
            {
                ReleaseOutcome(release, mode, "create-closing-secret");
            }

            await AssertNoFrameOrResetAsync(create).ConfigureAwait(false);
            Expect.That(hub.MayReadCalls == 0, $"MayRead ran {hub.MayReadCalls} times");
        }
        finally
        {
            holdClose.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    [Arguments("allow")]
    [Arguments("deny")]
    [Arguments("throw")]
    [Arguments("deadline")]
    public async Task SessionClosingWithLiveTokenWhileRefreshRejudgePendingStopsSilently(
        string mode
    )
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        var holdRejudge = 0;
        var rejudgeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, operation, _) =>
            {
                if (operation.Key == BoardHub.Key && Volatile.Read(ref holdRejudge) == 1)
                {
                    rejudgeEntered.TrySetResult();
                    return new ValueTask<bool>(release.Task);
                }

                return new ValueTask<bool>(true);
            }
        );
        var holdClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var closeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(
            recordHubs: [hub],
            authorizer: authorizer,
            rejudgeDeadline: TimeSpan.FromSeconds(5)
        );
        harness.HoldServerClose = holdClose;
        harness.ServerCloseEntered = closeEntered;
        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnRejudgeFinished = () => rejudged.TrySetResult();
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        try
        {
            var record = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", SlotValue.NullValue.Instance)
                )
                .ConfigureAwait(false);
            var first = await harness
                .ReadStreamAsync(record)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(first is { Type: FrameType.Message }, $"got {first?.Type}");

            Volatile.Write(ref holdRejudge, 1);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

            await rejudgeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            var marked = harness.Server.TryMarkRevokedOrPending("s1", FixtureValidator.ISSUER);
            Expect.That(marked, "expected session to be marked closing");

            if (mode == "deadline")
            {
                harness.Time.Advance(TimeSpan.FromSeconds(6));
            }
            else
            {
                ReleaseOutcome(release, mode, "rejudge-closing-secret");
            }

            await rejudged.Task.WaitAsync(Bound).ConfigureAwait(false);
            await AssertNoFrameOrResetAsync(record).ConfigureAwait(false);
            Expect.That(hub.MayReadCalls == 0, $"MayRead ran {hub.MayReadCalls} times");
        }
        finally
        {
            holdClose.TrySetResult();
            release.TrySetResult(false);
        }
    }

    [Test]
    public async Task RefreshStoredDuringPendingRejoinAuthorizerLoopsAndChecksLatestPrincipal()
    {
        var calls = 0;
        var secondEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 2)
                {
                    secondEntered.TrySetResult();
                    return new ValueTask<bool>(secondRelease.Task);
                }

                if (n == 3)
                {
                    return new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var stream = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                )
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var firstRefresh = await harness
                .ReadControlAsync()
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(firstRefresh is { Type: FrameType.Refreshed }, $"got {firstRefresh?.Type}");
            joinRelease.TrySetResult();

            await secondEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var secondRefresh = await harness
                .ReadControlAsync()
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(
                secondRefresh is { Type: FrameType.Refreshed },
                $"got {secondRefresh?.Type}"
            );
            secondRelease.TrySetResult(true);

            var problem = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status}");
            Expect.That(
                authorizer.Calls == 3,
                $"expected 3 authorizer calls, got {authorizer.Calls}"
            );
            Expect.That(harness.Handler.EnteredCount == 0, "denied second-pass duplex ran handler");
        }
        finally
        {
            joinRelease.TrySetResult();
            secondRelease.TrySetResult(false);
        }
    }

    [Test]
    public async Task RefreshStoredDuringPendingClientChannelRejoinAuthorizerLoopsAndChecksLatestPrincipal()
    {
        var calls = 0;
        var secondEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondRelease = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var authorizer = new ScriptedAuthorizer(
            (_, _, _) =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 2)
                {
                    secondEntered.TrySetResult();
                    return new ValueTask<bool>(secondRelease.Task);
                }

                if (n == 3)
                {
                    return new ValueTask<bool>(false);
                }

                return new ValueTask<bool>(true);
            }
        );
        await using var harness = SessionHarness.StartReady(authorizer: authorizer);
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var joinEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var joinRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.BeforeLiveJoin = () =>
        {
            joinEntered.TrySetResult();
            joinRelease.Task.GetAwaiter().GetResult();
        };
        try
        {
            var channel = await harness
                .OpenOperationAsync("v1/alerts/client")
                .ConfigureAwait(false);
            await joinEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var firstRefresh = await harness
                .ReadControlAsync()
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(firstRefresh is { Type: FrameType.Refreshed }, $"got {firstRefresh?.Type}");
            joinRelease.TrySetResult();

            await secondEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var secondRefresh = await harness
                .ReadControlAsync()
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(
                secondRefresh is { Type: FrameType.Refreshed },
                $"got {secondRefresh?.Type}"
            );
            secondRelease.TrySetResult(true);

            var problem = await harness
                .ReadStreamAsync(channel)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status}");
            Expect.That(
                authorizer.Calls == 3,
                $"expected 3 authorizer calls, got {authorizer.Calls}"
            );
            Expect.That(harness.Server.LiveCount == 0, $"live count {harness.Server.LiveCount}");
        }
        finally
        {
            joinRelease.TrySetResult();
            secondRelease.TrySetResult(false);
        }
    }

    private static void ReleaseOutcome(
        TaskCompletionSource<bool> release,
        string mode,
        string message
    )
    {
        switch (mode)
        {
            case "allow":
                release.TrySetResult(true);
                break;
            case "deny":
                release.TrySetResult(false);
                break;
            case "throw":
                release.TrySetException(new InvalidOperationException(message));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    private static async Task AssertNoFrameAsync(IDuplexStream stream)
    {
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            var raw = await stream.ReadAsync(quiet.Token).ConfigureAwait(false);
            Expect.That(raw.Length == 0, $"expected no frame, got {raw.Length} bytes");
        }
        catch (OperationCanceledException) when (quiet.IsCancellationRequested)
        {
            // No frame was written while the session ended.
        }
    }

    private static async Task AssertNoFrameOrResetAsync(IDuplexStream stream)
    {
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            var raw = await stream.ReadAsync(quiet.Token).ConfigureAwait(false);
            Expect.That(false, $"expected no frame or reset, got {raw.Length} bytes");
        }
        catch (OperationCanceledException) when (quiet.IsCancellationRequested)
        {
            // Neither a frame nor a reset was written while the session ended.
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (!condition())
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    private sealed class ClaimsValidator(IReadOnlyList<string> groups) : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = token;
            _ = cancellationToken;
            var claims = new Dictionary<string, IReadOnlyList<string>> { ["groups"] = groups };
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal("s1", FixtureValidator.ISSUER, ["member"], now, claims),
                    now.AddMinutes(5)
                )
            );
        }
    }
}
