using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ProblemCodesRestTests
{
    [Test]
    public void FiveRestCodesMatchTheSessionTable()
    {
        Expect.That(
            ProblemCodes.UnsupportedMediaType.Status == 400,
            "unsupported-media-type status"
        );
        Expect.That(
            ProblemCodes.UnsupportedMediaType.Title == "unsupported-media-type",
            "unsupported-media-type title"
        );
        Expect.That(
            ProblemCodes.UnsupportedMediaType.Type
                == ProblemCodes.TypePrefix + "unsupported-media-type",
            "unsupported-media-type type"
        );
        Expect.That(ProblemCodes.QueryNotAllowed.Status == 400, "query-not-allowed status");
        Expect.That(
            ProblemCodes.QueryNotAllowed.Title == "query-not-allowed",
            "query-not-allowed title"
        );
        Expect.That(ProblemCodes.TokenInUrl.Status == 400, "token-in-url status");
        Expect.That(ProblemCodes.TokenInUrl.Title == "token-in-url", "token-in-url title");
        Expect.That(ProblemCodes.Validation.Status == 422, "validation status");
        Expect.That(ProblemCodes.Validation.Title == "validation", "validation title");
        Expect.That(ProblemCodes.Unavailable.Status == 503, "unavailable status");
        Expect.That(ProblemCodes.Unavailable.Title == "unavailable", "unavailable title");
    }
}
