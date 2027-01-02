using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The sessions of a host that ended and still hold calls (OT-SES-266): no longer active, so they are not counted and
/// hold no place, but a revocation of their subject still stops what they would start or give.
/// </summary>
internal sealed class HeldSessions
{
    private readonly List<SessionServer> _servers = [];

    /// <summary>Tests run code between the two scans of a revocation by subject. Production leaves it null.</summary>
    internal Action? BetweenScans { get; set; }

    internal void Keep(SessionServer server)
    {
        if (!server.MayHold)
        {
            return;
        }

        lock (_servers)
        {
            _servers.Add(server);
        }

        _ = ForgetWhenSettledAsync(server);
    }

    internal void Revoke(string subject, string issuer)
    {
        SessionServer[] held;
        lock (_servers)
        {
            held = [.. _servers];
        }

        foreach (var server in held)
        {
            // False for a closed session: there is no close to write, and what it held is dropped.
            _ = server.TryMarkRevokedOrPending(subject, issuer);
        }
    }

    internal void CollectActiveSubjects(ISet<(string Subject, string Issuer)> destination)
    {
        SessionServer[] held;
        lock (_servers)
        {
            held = [.. _servers];
        }

        foreach (var server in held)
        {
            if (server.TryGetAuthenticatedSubject(out var subject, out var issuer))
            {
                destination.Add((subject, issuer));
            }
        }
    }

    private async Task ForgetWhenSettledAsync(SessionServer server)
    {
        await server.WhenHeldSettled.ConfigureAwait(false);
        lock (_servers)
        {
            _servers.Remove(server);
        }
    }
}
