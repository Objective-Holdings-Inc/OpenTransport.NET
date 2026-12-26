using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.AgUi;

/// <summary>
/// Thread-safe registry of active AG-UI runs keyed by <c>(owner, runId)</c> so one authenticated subject
/// can cancel its own run across hub instances without ever cancelling another subject's run.
/// </summary>
public sealed class AguiRunRegistry
{
    private readonly ConcurrentDictionary<(string Owner, string RunId), CancellationTokenSource> _runs =
        new();

    /// <summary>Cancels the active run identified by <paramref name="runId"/> for <paramref name="owner"/>.</summary>
    /// <param name="runId">The run identifier to cancel.</param>
    /// <param name="owner">The authenticated subject or session owner token that owns the run.</param>
    /// <param name="cancellationToken">Cancellation token for the cancel request itself.</param>
    /// <returns><see langword="true"/> if an active run matching both <paramref name="owner"/> and <paramref name="runId"/> was found and signalled; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="runId"/> is <see langword="null"/> or whitespace.</exception>
    public async ValueTask<bool> CancelAsync(
        string runId,
        string? owner,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(owner))
        {
            return false;
        }

        if (!_runs.TryGetValue((owner, runId), out var cts))
        {
            return false;
        }

        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The run already finished and disposed its CancellationTokenSource.
        }

        return true;
    }

    internal void Register(string owner, string runId, CancellationTokenSource cts) =>
        _runs[(owner, runId)] = cts;

    internal void Unregister(string owner, string runId, CancellationTokenSource cts) =>
        _runs.TryRemove(KeyValuePair.Create((owner, runId), cts));
}
