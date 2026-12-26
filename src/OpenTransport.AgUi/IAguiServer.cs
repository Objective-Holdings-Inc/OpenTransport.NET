using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.AgUi;

/// <summary>Session-composable server contract for running, inspecting, and cancelling AG-UI 1.1 agents.</summary>
public interface IAguiServer
{
    /// <summary>Executes an AG-UI run and streams its events.</summary>
    /// <param name="input">Run input carrying thread, run identifier, messages, and optional state/tools/resume data.</param>
    /// <param name="context">Optional OpenTransport call context providing caller identity and transport metadata.</param>
    /// <param name="cancellationToken">Cancellation token for the stream.</param>
    /// <returns>An asynchronous stream of <see cref="AguiEvent"/> values beginning with <see cref="RunStartedEvent"/>.</returns>
    IAsyncEnumerable<AguiEvent> RunAsync(
        RunAgentInput input,
        CallContext? context,
        CancellationToken cancellationToken
    );

    /// <summary>Returns the capabilities advertised by this agent.</summary>
    /// <param name="cancellationToken">Cancellation token for the request.</param>
    /// <returns>The agent's <see cref="AgentCapabilities"/>.</returns>
    ValueTask<AgentCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken);

    /// <summary>Cancels an active run owned by the caller.</summary>
    /// <param name="request">Cancellation request naming the target run identifier.</param>
    /// <param name="context">Optional OpenTransport call context identifying the caller.</param>
    /// <param name="cancellationToken">Cancellation token for the cancel request.</param>
    /// <returns>An <see cref="AguiAck"/> whose <see cref="AguiAck.Ok"/> indicates whether a matching run was signalled.</returns>
    ValueTask<AguiAck> CancelRunAsync(
        CancelRunRequest request,
        CallContext? context,
        CancellationToken cancellationToken
    );
}
