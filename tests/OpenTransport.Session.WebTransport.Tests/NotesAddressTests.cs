// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Net;
using OpenTransport.Samples.Notes;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The Notes sample builds its address from the endpoint the listener reported, and resolves what a
/// client connects to through <see cref="SessionBaseAddress"/>. A listener that reports no single host
/// does not get one chosen for it.
/// </summary>
internal sealed class NotesAddressTests
{
    [Test]
    public void FromListener_UsesBoundEndpoint()
    {
        var bound = new IPEndPoint(IPAddress.Loopback, 41234);
        var uri = NotesAddress.FromListener(bound, NotesHost.Mount);
        Expect.That(
            uri == new Uri($"https://{IPAddress.Loopback}:41234/{NotesHost.Mount}"),
            uri.ToString()
        );
        InvalidOperationException? error = null;
        try
        {
            _ = NotesAddress.FromListener(new IPEndPoint(IPAddress.Loopback, 0), NotesHost.Mount);
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        Expect.That(error is not null, "port 0 was accepted as a reported address");
    }

    [Test]
    public void FromListener_RefusesAWildcardBindInsteadOfChoosingAHost()
    {
        foreach (
            var wildcard in new[] { IPAddress.Any, IPAddress.IPv6Any, IPAddress.Any.MapToIPv6() }
        )
        {
            InvalidOperationException? error = null;
            try
            {
                _ = NotesAddress.FromListener(new IPEndPoint(wildcard, 41234), NotesHost.Mount);
            }
            catch (InvalidOperationException ex)
            {
                error = ex;
            }

            Expect.That(error is not null, $"{wildcard} was turned into a host");
            Expect.That(
                error!.Message.Contains(
                    SessionBaseAddress.EnvironmentVariable,
                    StringComparison.Ordinal
                ),
                error.Message
            );
        }
    }
}
