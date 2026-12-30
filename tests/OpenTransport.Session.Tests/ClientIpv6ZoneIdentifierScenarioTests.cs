// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Walks <c>client.json::client-ipv6-zone-identifier</c> (OT-SES-030, OT-SES-032): every
/// <c>open-session</c> address is refused naming the zone-identifier fault class before any
/// connection or name lookup, and never as a remote host over plain <c>ws</c>.
/// </summary>
internal sealed class ClientIpv6ZoneIdentifierScenarioTests
{
    private static readonly Func<string, string?> NoEnvironment = static _ => null;

    [Test]
    public async Task ClientIpv6ZoneIdentifier_EveryOpenSessionAddressIsRefusedAsZoneIdentifier()
    {
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "client.json")
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var scenario = document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "client-ipv6-zone-identifier");
        var steps = scenario
            .GetProperty("steps")
            .EnumerateArray()
            .Where(s =>
                s.TryGetProperty("do", out var action)
                && action.GetString() == "open-session"
                && s.TryGetProperty("expect", out var expect)
                && expect.GetString() == "refused"
            )
            .ToList();
        Expect.That(
            steps.Count > 0,
            "client-ipv6-zone-identifier has no refused open-session steps"
        );

        foreach (var step in steps)
        {
            var address = step.GetProperty("address").GetString()!;
            var error = Throws(() => SessionBaseAddress.Resolve(null, address, NoEnvironment));
            Expect.That(
                error.Message.Contains("zone identifier", StringComparison.Ordinal)
                    && !error.Message.Contains("remote host", StringComparison.Ordinal),
                $"{address}: {error.Message}"
            );
        }
    }

    private static InvalidOperationException Throws(Func<Uri> resolve)
    {
        Uri accepted;
        try
        {
            accepted = resolve();
        }
        catch (InvalidOperationException error)
        {
            return error;
        }

        throw new InvalidOperationException($"the address was accepted: {accepted}");
    }
}
