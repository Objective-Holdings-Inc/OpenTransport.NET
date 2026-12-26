using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.AgUi;

/// <summary>
/// Session-composable base class implementing AG-UI 1.1 run lifecycle semantics: input validation,
/// single active run per session instance, owner-scoped cancellation via <see cref="AguiRunRegistry"/>,
/// and leading <see cref="RunStartedEvent"/> emission with deduplication.
/// Concrete <c>[OpenTransportHub]</c> subclasses declare <c>[OpenTransportOperation]</c> methods that forward to
/// <see cref="RunAsync"/>, <see cref="GetCapabilitiesAsync"/>, and <see cref="CancelRunAsync"/>.
/// </summary>
public abstract class AguiRunSession : IAguiServer
{
    private readonly AguiRunRegistry _registry;
    private readonly string _anonymousOwner = "anon:" + Guid.NewGuid().ToString("N");
    private readonly Lock _runGate = new();
    private CancellationTokenSource? _activeRunCts;

    /// <summary>Initializes a session with a dedicated <see cref="AguiRunRegistry"/>.</summary>
    protected AguiRunSession()
        : this(new AguiRunRegistry()) { }

    /// <summary>Initializes a session backed by the supplied <see cref="AguiRunRegistry"/>.</summary>
    /// <param name="registry">Shared run registry enabling cross-instance cancellation for the same owner.</param>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> is <see langword="null"/>.</exception>
    protected AguiRunSession(AguiRunRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    /// <summary>Capabilities advertised by <see cref="GetCapabilitiesAsync"/>.</summary>
    public virtual AgentCapabilities Capabilities { get; } = new();

    /// <inheritdoc />
    public IAsyncEnumerable<AguiEvent> RunAsync(
        RunAgentInput input,
        CallContext? context,
        CancellationToken cancellationToken
    )
    {
        if (
            input is null
            || string.IsNullOrWhiteSpace(input.ThreadId)
            || string.IsNullOrWhiteSpace(input.RunId)
            || input.Messages is null
        )
        {
            throw new ProblemException(
                ProblemCodes.Create(
                    400,
                    "invalid-data",
                    "threadId, runId, and messages are required."
                )
            );
        }

        return RunCoreAsync(input, context, cancellationToken);
    }

    /// <inheritdoc />
    public virtual ValueTask<AgentCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Capabilities);
    }

    /// <inheritdoc />
    public virtual async ValueTask<AguiAck> CancelRunAsync(
        CancelRunRequest request,
        CallContext? context,
        CancellationToken cancellationToken
    )
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RunId))
        {
            throw new ProblemException(
                ProblemCodes.Create(400, "invalid-data", "runId is required.")
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        var owner = ResolveOwner(context);
        var cancelled = await _registry
            .CancelAsync(request.RunId, owner, cancellationToken)
            .ConfigureAwait(false);
        return new AguiAck { Ok = cancelled };
    }

    /// <summary>Produces the event stream for one validated run.</summary>
    /// <param name="input">Validated run input.</param>
    /// <param name="context">Optional OpenTransport call context.</param>
    /// <param name="cancellationToken">Token cancelled when the caller disconnects, cancels the run, or starts a newer run on this session.</param>
    /// <returns>The stream of events produced by the agent implementation.</returns>
    protected abstract IAsyncEnumerable<AguiEvent> ExecuteRunAsync(
        RunAgentInput input,
        CallContext? context,
        CancellationToken cancellationToken
    );

    /// <summary>Builds the leading <see cref="RunStartedEvent"/> emitted before <see cref="ExecuteRunAsync"/> yields.</summary>
    /// <param name="input">Validated run input.</param>
    /// <returns>A <see cref="RunStartedEvent"/> carrying <see cref="AguiProtocol.Version"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is <see langword="null"/>.</exception>
    protected virtual RunStartedEvent CreateRunStarted(RunAgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new RunStartedEvent
        {
            ThreadId = input.ThreadId,
            RunId = input.RunId,
            ProtocolVersion = AguiProtocol.Version,
            ParentRunId = input.ParentRunId,
            Input = input,
        };
    }

    private string ResolveOwner(CallContext? context) =>
        !string.IsNullOrEmpty(context?.Principal?.Subject)
            ? context.Principal.Subject
            : _anonymousOwner;

    private async IAsyncEnumerable<AguiEvent> RunCoreAsync(
        RunAgentInput input,
        CallContext? context,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var owner = ResolveOwner(context);
        CancellationTokenSource? previous;
        CancellationTokenSource linked;
        lock (_runGate)
        {
            previous = _activeRunCts;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeRunCts = linked;
            _registry.Register(owner, input.RunId, linked);
        }

        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Previous run already finished and disposed its CTS.
            }
        }

        try
        {
            yield return CreateRunStarted(input);
            await foreach (
                var evt in ExecuteRunAsync(input, context, linked.Token).ConfigureAwait(false)
            )
            {
                if (
                    evt is RunStartedEvent started
                    && string.Equals(started.RunId, input.RunId, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                yield return evt;
            }
        }
        finally
        {
            lock (_runGate)
            {
                if (ReferenceEquals(_activeRunCts, linked))
                {
                    _activeRunCts = null;
                }
            }

            _registry.Unregister(owner, input.RunId, linked);
            linked.Dispose();
        }
    }
}
