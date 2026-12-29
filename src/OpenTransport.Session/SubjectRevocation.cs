using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

internal static class SubjectRevocation
{
    internal static int Count<TSession>(
        List<TSession> tracked,
        Func<TSession, SessionServer> serverOf,
        string subject,
        string issuer
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        var count = 0;
        lock (tracked)
        {
            foreach (var session in tracked)
            {
                if (serverOf(session).MatchesActiveSubject(subject, issuer))
                {
                    count++;
                }
            }
        }

        return count;
    }

    internal static async ValueTask<int> RevokeAsync<TSession>(
        List<TSession> tracked,
        HeldSessions held,
        Func<TSession, SessionServer> serverOf,
        string subject,
        string issuer,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(issuer);
        List<SessionServer>? targets = null;
        lock (tracked)
        {
            foreach (var session in tracked)
            {
                var server = serverOf(session);
                if (server.TryMarkRevokedOrPending(subject, issuer))
                {
                    targets ??= [];
                    targets.Add(server);
                }
            }
        }

        held.BetweenScans?.Invoke();
        // After the tracked sessions: a session that ends meanwhile is kept here before it is no longer tracked.
        held.Revoke(subject, issuer);
        if (targets is null)
        {
            return 0;
        }

        var tasks = new Task<Exception?>[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            tasks[i] = RevokeOneAsync(targets[i], cancellationToken);
        }

        var errors = await Task.WhenAll(tasks).ConfigureAwait(false);
        ThrowIfAny(errors, cancellationToken);
        return targets.Count;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Every target must be attempted and awaited before any failure is propagated to the caller."
    )]
    private static async Task<Exception?> RevokeOneAsync(
        SessionServer server,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await server.RevokeAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void ThrowIfAny(Exception?[] errors, CancellationToken cancellationToken)
    {
        List<Exception>? failures = null;
        var allCanceled = true;
        foreach (var error in errors)
        {
            if (error is not null)
            {
                failures ??= [];
                failures.Add(error);
                if (error is not OperationCanceledException)
                {
                    allCanceled = false;
                }
            }
        }

        if (failures is null)
        {
            return;
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (allCanceled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Revoking matching sessions was canceled.",
                cancellationToken
            );
        }

        throw new AggregateException(failures);
    }
}
