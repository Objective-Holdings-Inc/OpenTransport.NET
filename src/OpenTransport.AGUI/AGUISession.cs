// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.AGUI;

/// <summary>
/// Server-side adapter for running an AG-UI 1.0 agent on a session-only hub <c>server-stream</c>
/// operation whose request and responses use the OpenTransport <c>json</c> kind.
/// </summary>
public static class AGUISession
{
    /// <summary>
    /// Validates and decodes <paramref name="input"/> as a <see cref="RunAgentInput"/>, invokes
    /// <paramref name="handler"/>, and yields each emitted <see cref="BaseEvent"/> as an
    /// OpenTransport <see cref="JsonNode"/>.
    /// </summary>
    /// <param name="input">The incoming request <see cref="JsonNode"/>.</param>
    /// <param name="handler">The agent run handler.</param>
    /// <param name="cancellationToken">Cancels the run when the client resets or closes the stream.</param>
    /// <returns>The stream of encoded AG-UI events.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="input"/> or <paramref name="handler"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ProblemException">
    /// <paramref name="input"/> is not a valid AG-UI 1.0 <see cref="RunAgentInput"/> (answered with
    /// <c>PROBLEM</c> 400 <c>invalid-data</c> before <paramref name="handler"/> starts).
    /// </exception>
    /// <exception cref="WireEncodeException">
    /// An event from <paramref name="handler"/> cannot be encoded as OpenTransport <c>json</c>. The
    /// exception mapper forces status 500; this is never reported as 400.
    /// </exception>
    /// <remarks>
    /// The hosting hub operation must list <c>400</c> in its <c>Problems</c>. Unhandled exceptions
    /// from <paramref name="handler"/> and events that the <c>json</c> kind cannot carry propagate
    /// as failures and never synthesize a <c>RUN_FINISHED</c> event. Encode failures surface as
    /// <see cref="WireEncodeException"/> so hosts cannot map them to a declared 400.
    /// </remarks>
    public static async IAsyncEnumerable<JsonNode> RunAsync(
        JsonNode input,
        Func<RunAgentInput, CancellationToken, IAsyncEnumerable<BaseEvent>> handler,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(handler);

        var runInput = ValidateAndReadInput(input);
        var events = handler(runInput, cancellationToken);
        if (events is null)
        {
            throw new InvalidOperationException(
                "The AG-UI agent handler returned a null event stream."
            );
        }

        await foreach (var evt in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ArgumentNullException.ThrowIfNull(evt);
            JsonNode encoded;
            try
            {
                encoded = AGUIJson.ToJsonNode(evt);
            }
            catch (AguiJsonEncodeException ex)
            {
                throw new WireEncodeException(ex.Reason);
            }

            yield return encoded;
        }
    }

    private static RunAgentInput ValidateAndReadInput(JsonNode input)
    {
        AguiRunAgentInputValidation.Validate(input);

        try
        {
            return AGUIJson.ReadRunAgentInput(input);
        }
        catch (FormatException)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
        catch (JsonException)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
        catch (AGUIUnknownEventTypeException)
        {
            throw new ProblemException(ProblemCodes.InvalidData);
        }
    }
}
