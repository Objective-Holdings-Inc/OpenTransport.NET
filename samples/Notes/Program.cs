using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Samples.Notes;

/// <summary>
/// A plain in-process run on <see cref="TimeProvider.System"/>, or <c>--serve</c> which listens until
/// stdin closes. The in-process run does not wait for the auto-refresh timer. A 300 s token with the
/// default five-minute margin is scheduled at 150 s (OT-SES-258); this process sends one
/// <c>REFRESH</c> itself and exits. The test <c>NotesSampleTests</c> advances a
/// <see cref="TimeProvider"/> so the timer fires without that wait.
/// </summary>
internal static class Program
{
    /// <summary>Runs the loop once.</summary>
    /// <param name="args"><c>--serve</c> listens until stdin closes. Anything else is refused.</param>
    /// <returns>0 when the flow completed, or 2 when <paramref name="args"/> is not understood.</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--serve"])
        {
            return await NotesServe.RunAsync().ConfigureAwait(false);
        }

        if (args.Length != 0)
        {
            await Console
                .Error.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"usage: notes [--serve]")
                )
                .ConfigureAwait(false);
            return 2;
        }

        var certificate = NotesCertificate.Create();
        try
        {
            var tokens = new NotesTokens(TimeProvider.System, TimeSpan.FromSeconds(300));
            var loop = await NotesLoop
                .RunAsync(certificate, TimeProvider.System, tokens, null, CancellationToken.None)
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
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"notes: refreshed, {lifetime.TotalSeconds:0} s left, subject {loop.Refreshed.Principal?.Subject}"
                    )
                );
                if (loop.Refreshed.Principal?.Subject != PlaceholderCredentialValidator.Subject)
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
