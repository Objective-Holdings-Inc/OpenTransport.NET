// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// A plain in-process run on <see cref="TimeProvider.System"/>, or <c>--serve</c> which listens until
/// stdin closes; <c>--serve</c> takes <c>--allow-origin &lt;origin&gt;</c> any number of times to let a browser
/// page of that exact origin connect (see <see cref="NotesArguments"/>). The in-process run does not wait for
/// the auto-refresh timer. A 300 s token with the default five-minute margin is scheduled at 150 s
/// (OT-SES-258); this process sends one <c>REFRESH</c> itself and exits. The test <c>NotesSampleTests</c>
/// advances a <see cref="TimeProvider"/> so the timer fires without that wait.
/// </summary>
internal static class Program
{
    private static readonly TimeSpan HookWait = TimeSpan.FromSeconds(10);

    /// <summary>Runs the loop once.</summary>
    /// <param name="args">
    /// <c>--serve</c> listens until stdin closes, with <c>--allow-origin &lt;origin&gt;</c> for each browser origin it lets in
    /// besides the sample's own. Anything else is refused.
    /// </param>
    /// <returns>0 when the flow completed, or 2 when <paramref name="args"/> is not understood.</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 0)
        {
            if (!NotesArguments.TryReadServe(args, out var origins, out var error))
            {
                await Console
                    .Error.WriteLineAsync(
                        string.Create(CultureInfo.InvariantCulture, $"notes: {error}")
                    )
                    .ConfigureAwait(false);
                return 2;
            }

            return await NotesServe.RunAsync(origins).ConfigureAwait(false);
        }

        var certificate = NotesCertificate.Create();
        try
        {
            var tokens = new NotesTokens(TimeProvider.System, TimeSpan.FromSeconds(300));
            var loop = await NotesLoop
                .RunAsync(
                    certificate,
                    TimeProvider.System,
                    tokens,
                    null,
                    null,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            await using (loop.ConfigureAwait(false))
            {
                var lifetimeSoFar =
                    loop.Client.Lifetime
                    ?? throw new InvalidOperationException("The handshake did not set a lifetime.");
                var margin = TimeSpan.FromMinutes(SessionLimits.RefreshBeforeExpirationMinutes);
                var delay = RefreshSchedule.Delay(lifetimeSoFar, margin);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"notes: unary {loop.UnaryText}, opened {loop.OpenedText}, edited {loop.EditedText}"
                    )
                );
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"notes: a 300 s token schedules auto-refresh in {delay.TotalSeconds:0} s (OT-SES-258). This process does not wait; it sends one REFRESH now."
                    )
                );
                var lifetime = await loop
                    .Client.RefreshAuthenticationAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                // The server runs OnCredentialRefreshed after it starts to write REFRESHED (it may still be running), so wait for it.
                var principal = await loop
                    .Refreshed.First.WaitAsync(HookWait)
                    .ConfigureAwait(false);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"notes: refreshed, {lifetime.TotalSeconds:0} s left, subject {principal.Subject}"
                    )
                );
                if (principal.Subject != PlaceholderCredentialValidator.Subject)
                {
                    return 1;
                }
            }

            return 0;
        }
        finally
        {
            certificate.Dispose();
        }
    }
}
