// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// The access-token provider (OT-SES-258). Each call mints a new placeholder token. When the clock has
/// not moved, <c>iat</c> is one tick later than the previous token so check 5 can see a newer credential.
/// A 300 s lifetime with the default five-minute margin schedules auto-refresh at 150 s
/// (<see cref="RefreshSchedule.Delay"/>). This provider does not wait for that timer.
/// </summary>
internal sealed class NotesTokens
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;
    private readonly object _gate = new();
    private DateTimeOffset? _lastIssuedAt;

    /// <summary>Builds a provider that reads <paramref name="time"/> for <c>iat</c> and <c>exp</c>.</summary>
    /// <param name="time">The clock. The sample test injects one it can advance. A plain run uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="lifetime">The token lifetime. The sample uses 300 s, under the one-hour cap (OT-SES-224).</param>
    public NotesTokens(TimeProvider time, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        _time = time;
        _lifetime = lifetime;
    }

    /// <summary>The <see cref="AccessTokenProvider"/> delegate.</summary>
    /// <param name="forceRefresh">The client sets this after <c>stale-credential</c>. This provider always mints.</param>
    /// <param name="cancellationToken">Cancels the fetch. This provider does not block.</param>
    /// <returns>The next token.</returns>
    public ValueTask<string?> Provide(bool forceRefresh, CancellationToken cancellationToken)
    {
        _ = forceRefresh;
        _ = cancellationToken;
        return new ValueTask<string?>(MintNext());
    }

    private string MintNext()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var issuedAt = _lastIssuedAt is { } last && now <= last ? last.AddTicks(1) : now;
            _lastIssuedAt = issuedAt;
            var expires = issuedAt + _lifetime;
            return PlaceholderCredentialValidator.Mint(
                PlaceholderCredentialValidator.Subject,
                PlaceholderCredentialValidator.Issuer,
                NotesHost.Roles,
                issuedAt,
                expires
            );
        }
    }
}
