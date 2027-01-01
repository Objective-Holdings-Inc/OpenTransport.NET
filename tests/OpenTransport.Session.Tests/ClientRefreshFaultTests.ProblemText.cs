using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-404: the text of a problem is the peer's. The text a client composes about a failed call holds the status and,
// when `type` is the protocol prefix and a code of the table of section 6.2, that code, and no title, detail, message,
// path or other type.
internal sealed partial class ClientRefreshFaultTests
{
    private const string Hostile = "\u001b[31mINJECTED\nforged log line";

    private static Problem HostileProblem(string type, int status) =>
        new(
            "detail-secret " + Hostile,
            [new ProblemError("message " + Hostile, "/path " + Hostile)],
            status,
            "title " + Hostile,
            type
        );

    [Test]
    [Arguments("https://evil.example/" + Hostile, 500, "500")]
    [Arguments(ProblemCodes.TypePrefix + "not-a-code-of-the-table", 503, "503")]
    [Arguments(ProblemCodes.TypePrefix + "forbidden", 403, "403 forbidden")]
    [Arguments(ProblemCodes.TypePrefix + "forbidden" + Hostile, 403, "403")]
    [Arguments("", 404, "404")]
    public void OtSes404_TheMessageOfAProblemHoldsTheStatusAndATableCodeOnly(
        string type,
        int status,
        string expected
    )
    {
        var problem = HostileProblem(type, status);
        var exception = new RemoteProblemException(problem);

        Expect.That(
            exception.Message == $"The server answered the call with the problem {expected}.",
            exception.Message
        );
        Expect.That(ReferenceEquals(exception.Problem, problem), "the problem is not as received");
        Expect.That(
            exception.Problem.Title == problem.Title
                && exception.Problem.Detail == problem.Detail
                && exception.Problem.Type == problem.Type
                && exception.Problem.Errors.Count == 1,
            "the members are not exactly as received"
        );
    }

    /// <summary>
    /// A refused refresh fails the call with a message that names no text of the peer, and the event carries the problem as
    /// received.
    /// </summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes404_ARefusedRefreshNamesNoTextOfThePeer()
    {
        var time = Clock();
        var pair = Pair();
        await using var client = Client(
            pair,
            time,
            auto: false,
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        Problem? reported = null;
        client.AuthenticationRefreshFailed += problem => reported = problem;
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        var problem = HostileProblem(ProblemCodes.TypePrefix + "unauthenticated", 401);
        await WriteServerControlAsync(
                pair,
                FrameType.Problem,
                (c, o) => ProtocolCodec.WriteProblem(c, o, problem)
            )
            .ConfigureAwait(false);
        var failure = await Catch(refresh).ConfigureAwait(false);

        Expect.That(
            failure
                is InvalidOperationException { Message: "REFRESH refused: 401 unauthenticated" },
            $"the refresh ended with {D(failure)}"
        );
        Expect.That(
            reported is { Status: 401 } && reported.Title == problem.Title,
            "the event did not carry the problem as received"
        );
    }
}
