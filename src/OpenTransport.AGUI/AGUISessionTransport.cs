// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using AGUI.Client;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.AGUI;

/// <summary>
/// Client-side <see cref="IAGUITransport"/> adapter that sends an AG-UI <see cref="RunAgentInput"/>
/// and reads <see cref="BaseEvent"/> responses as strict OpenTransport <see cref="JsonNode"/> values
/// over any session transport (WebTransport or WebSocket).
/// </summary>
public sealed class AGUISessionTransport : IAGUITransport
{
    private const string UNKNOWN_EVENT_SKIPPED_MESSAGE =
        "[ag-ui] Skipped an event of unrecognised type.";

    private readonly Func<JsonNode, CancellationToken, IAsyncEnumerable<JsonNode>> _send;

    /// <summary>
    /// Initializes a new instance of the <see cref="AGUISessionTransport"/> class.
    /// </summary>
    /// <param name="send">
    /// Delegate invoking the generated client method for the session-only hub <c>server-stream</c>
    /// operation.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="send"/> is <see langword="null"/>.</exception>
    public AGUISessionTransport(Func<JsonNode, CancellationToken, IAsyncEnumerable<JsonNode>> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        _send = send;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// <paramref name="input"/> cannot be encoded as OpenTransport <c>json</c>. The message is the
    /// <see cref="WireReason"/> code (matching a generated client's encode refusal).
    /// </exception>
    /// <remarks>
    /// Unknown event types are skipped with a constant trace warning at most once per call (matching
    /// the AG-UI SDK protobuf reader's habit of logging without the peer-chosen name). Malformed
    /// events with a missing or non-string <c>type</c> propagate as
    /// <see cref="System.Text.Json.JsonException"/> or <see cref="FormatException"/> and never
    /// synthesize a <c>RUN_FINISHED</c> event. Events the AG-UI .NET SDK accepts with empty required
    /// string members (for example a <c>TEXT_MESSAGE_CONTENT</c> without <c>delta</c>, or a
    /// <c>RUN_STARTED</c> without <c>threadId</c>) are also accepted here: that is a known SDK gap
    /// under owner decision G3, not an OpenTransport refusal. Encode failures for
    /// <paramref name="input"/> surface as <see cref="InvalidOperationException"/> with the
    /// <see cref="WireReason"/> code, matching generated clients.
    /// <para>
    /// When the peer stream ends without a terminal <c>RUN_FINISHED</c> or <c>RUN_ERROR</c>, this
    /// method completes normally and does not invent one. The application must check for a terminal
    /// event before treating the run as succeeded (AG-UI custom-transport rule).
    /// </para>
    /// <para>
    /// Exceptions raised while reading peer events may carry server-chosen text (for example an
    /// unknown message role in a <c>MESSAGES_SNAPSHOT</c>). Treat that text as untrusted: encode it
    /// before it goes to a log or to a screen, as with <see cref="RemoteProblemException"/>.
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<BaseEvent> SendAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(input);

        JsonNode inputNode;
        try
        {
            inputNode = AGUIJson.ToJsonNode(input);
        }
        catch (AguiJsonEncodeException ex)
        {
            throw new InvalidOperationException(ex.Reason.ToCode(), ex);
        }

        var stream = _send(inputNode, cancellationToken);
        if (stream is null)
        {
            throw new InvalidOperationException(
                "The AG-UI session transport delegate returned a null event stream."
            );
        }

        var warnedUnknown = false;
        await foreach (var node in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ArgumentNullException.ThrowIfNull(node);

            BaseEvent evt;
            try
            {
                evt = AGUIJson.ReadBaseEvent(node);
            }
            catch (AGUIUnknownEventTypeException)
            {
                // Open-at-the-top protocol: skip unrecognised type names only. Malformed payloads
                // (missing/non-string type, wrong shapes) must not be caught here. Never log the
                // peer-chosen name: it is untrusted and unbounded.
                if (!warnedUnknown)
                {
                    Trace.TraceWarning(UNKNOWN_EVENT_SKIPPED_MESSAGE);
                    warnedUnknown = true;
                }

                continue;
            }

            yield return evt;
        }
    }
}
