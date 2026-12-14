using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The two local problems of OT-SES-412 (<c>token-provider-failed</c> and <c>connection-lost</c>) are built by a client and
/// never written: their <c>type</c> values are reserved, a client refuses a peer's problem of such a type (OT-SES-403,
/// <c>range</c>) and a server answers a handler's problem of such a type with 500 <c>internal-error</c> (OT-SES-410).
/// </summary>
internal sealed class LocalProblemTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private const string Connection = "https://opentransport.dev/problems/connection-lost";

    private const string Provider = "https://opentransport.dev/problems/token-provider-failed";

    /// <summary>A problem of a reserved type is refused by a client whatever its status and title (byte for byte on the type).</summary>
    [Test]
    [Arguments(Connection, 503, "connection-lost", false)]
    [Arguments(Provider, 503, "token-provider-failed", false)]
    [Arguments(Connection, 400, "connection-lost", false)]
    [Arguments(Provider, 500, "something else", false)]
    [Arguments(Connection + "#x", 503, "connection-lost", true)]
    [Arguments(Connection + "/more", 503, "connection-lost", true)]
    [Arguments("https://opentransport.dev/problems/Connection-Lost", 503, "connection-lost", true)]
    [Arguments("https://OpenTransport.dev/problems/connection-lost", 503, "connection-lost", true)]
    [Arguments(Provider + " ", 503, "token-provider-failed", true)]
    [Arguments("https://app.example/problems/connection-lost", 503, "connection-lost", true)]
    public void OtSes412_AClientKeepsAProblemUnlessItsTypeIsReservedByteForByte(
        string type,
        int status,
        string title,
        bool kept
    )
    {
        var problem = new Problem(null, [], status, title, type);
        Expect.That(
            problem.HasAllowedStatus == kept,
            $"{type} {status}: kept {problem.HasAllowedStatus}, expected {kept}"
        );
    }

    /// <summary>A status outside OT-SES-401 is still refused: the reserved types add to it, they do not replace it.</summary>
    [Test]
    public void OtSes403_AStatusOutsideTheTableIsStillRefused()
    {
        Expect.That(
            !new Problem(
                null,
                [],
                418,
                "teapot",
                "https://app.example/problems/teapot"
            ).HasAllowedStatus,
            "418 was kept"
        );
        Expect.That(
            new Problem(
                null,
                [],
                503,
                "unavailable",
                "https://opentransport.dev/problems/unavailable"
            ).HasAllowedStatus,
            "503 unavailable was refused"
        );
    }

    /// <summary>
    /// A handler's problem whose type is reserved is answered with 500 <c>internal-error</c> even when the operation lists
    /// 503 (OT-SES-410, OT-SES-412); an ordinary 503 the handler raises still goes out as it is.
    /// </summary>
    [Test]
    [Arguments(Connection, "connection-lost", 500, "internal-error")]
    [Arguments(Provider, "token-provider-failed", 500, "internal-error")]
    [Arguments("https://app.example/problems/down", "down", 503, "down")]
    public async Task OtSes412_AHandlerProblemOfAReservedTypeIsAnsweredWithInternalError(
        string type,
        string sentTitle,
        int status,
        string title
    )
    {
        var handler = new ProblemHandler(new Problem(null, [], 503, sentTitle, type));
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/echo").ConfigureAwait(false);

        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        var body = harness.ReadProblem(frame!);
        Expect.That(
            body.Status == status && body.Title == title && body.Detail is null,
            $"{body.Status} {body.Title}"
        );
        Expect.That(
            !body.Type.EndsWith("connection-lost", StringComparison.Ordinal)
                && !body.Type.EndsWith("token-provider-failed", StringComparison.Ordinal),
            body.Type
        );
    }

    private sealed class ProblemHandler(Problem problem) : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => operation.WriteProblemAsync(problem, cancellationToken);
    }
}
