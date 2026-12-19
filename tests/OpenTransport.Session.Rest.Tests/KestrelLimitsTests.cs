using System;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class KestrelLimitsTests
{
    [Test]
    public void AuthorizationFieldAdmitsOneByteOverTheTokenCap()
    {
        var limits = new KestrelServerLimits();
        limits.ConfigureOpenTransportKestrelLimits();
        var floor = 32 * 1024 + KestrelServerLimitsExtensions.AuthorizationFieldBytes;
        Expect.That(limits.MaxRequestHeadersTotalSize >= floor, "header floor");
        Expect.That(limits.MaxRequestBufferSize >= floor, "buffer floor");
        Expect.That(
            limits.MaxRequestBodySize == SessionLimits.MessagePayload + 1,
            "body cap " + limits.MaxRequestBodySize
        );
    }

    [Test]
    public void RestHostOptionsRefuseWildcardOrigin()
    {
        Expect.Throws<ArgumentException>(() =>
        {
            _ = new RestHostOptions(["*"], new RestValidator());
        });
        Expect.Throws<ArgumentException>(() =>
        {
            _ = new RestHostOptions([null!], new RestValidator());
        });
        Expect.Throws<ArgumentException>(() =>
        {
            _ = new RestHostOptions([""], new RestValidator());
        });
    }
}
