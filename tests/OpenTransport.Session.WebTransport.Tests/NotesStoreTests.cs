using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Samples.Notes;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>The record hub of the notes sample, called directly.</summary>
internal sealed class NotesStoreTests
{
    [Test]
    public async Task ApplyToAMissingNoteIsGoneWithNoPayload()
    {
        var principal = new SessionPrincipal(
            "alice",
            "https://issuer.example",
            NotesHost.Roles,
            DateTimeOffset.UnixEpoch
        );

        var result = await new NotesStore()
            .ApplyAsync(
                Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50"),
                new NotePatch { Text = "late" },
                principal,
                SessionCodecKind.Json,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        Expect.That(result.Kind == RecordApplyKind.Gone, $"kind {result.Kind}");
        Expect.That(result.Payload.IsEmpty, "payload");
    }
}
