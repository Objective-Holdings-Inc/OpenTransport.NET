using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// The accepted REST call handed to <see cref="RestInvoke"/> after OT-SES-803 steps 1–8. Completing
/// with a unary payload, a server stream, or a problem is how the handler answers.
/// </summary>
public sealed class RestInvocation
{
    private RestCompletion _completion = RestCompletion.None;
    private byte[]? _unary;
    private IAsyncEnumerable<ReadOnlyMemory<byte>>? _stream;
    private TransferFile? _fileDownload;
    private Problem? _problem;

    internal RestInvocation(
        IReadOnlyList<SlotValue> parameters,
        SessionPrincipal? principal,
        SessionCodecKind requestCodec,
        SessionCodecKind responseCodec,
        CallContext context,
        ReadOnlyMemory<byte> requestBody,
        IAsyncEnumerable<ReadOnlyMemory<byte>> requestFrames,
        IServiceProvider requestServices
    )
    {
        Parameters = parameters;
        Principal = principal;
        RequestCodec = requestCodec;
        Codec = responseCodec;
        Context = context;
        RequestBody = requestBody;
        RequestFrames = requestFrames;
        RequestServices = requestServices;
    }

    /// <summary>The path parameters in catalog order.</summary>
    public IReadOnlyList<SlotValue> Parameters { get; }

    /// <summary>The principal, or <see langword="null"/> on an anonymous call.</summary>
    public SessionPrincipal? Principal { get; }

    /// <summary>The codec of the request body, chosen by <c>Content-Type</c>.</summary>
    public SessionCodecKind RequestCodec { get; }

    /// <summary>The codec of the response, chosen by <c>Accept</c>.</summary>
    public SessionCodecKind Codec { get; }

    /// <summary>The transport-neutral call context (<see cref="CallTransportKind.Rest"/>).</summary>
    public CallContext Context { get; }

    /// <summary>The unary or server-stream request body; empty when the method has none.</summary>
    public ReadOnlyMemory<byte> RequestBody { get; }

    /// <summary>The <c>MESSAGE</c> payloads of a client-stream request, in order, without <c>END</c>.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> RequestFrames { get; }

    /// <summary>The request's service provider (per-request hub scoping, OT-SES-840).</summary>
    public IServiceProvider RequestServices { get; }

    /// <summary>Answers with one encoded value (unary and client-stream).</summary>
    /// <param name="payload">The encoded response. Copied.</param>
    public void CompleteUnary(ReadOnlyMemory<byte> payload)
    {
        EnsureNone();
        _completion = RestCompletion.Unary;
        _unary = payload.ToArray();
    }

    /// <summary>
    /// Answers with a server stream. The runtime peeks the first item before it writes 200
    /// (OT-SES-820).
    /// </summary>
    /// <param name="items">The encoded <c>MESSAGE</c> payloads, then the runtime writes <c>END</c>.</param>
    public void CompleteServerStream(IAsyncEnumerable<ReadOnlyMemory<byte>> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        EnsureNone();
        _completion = RestCompletion.ServerStream;
        _stream = items;
    }

    /// <summary>Answers with a streamed file download (OT-SES-324, OT-SES-822, OT-SES-834).</summary>
    /// <param name="result">The file download metadata and byte chunks.</param>
    public void CompleteFileDownload(TransferFile result)
    {
        ArgumentNullException.ThrowIfNull(result);
        EnsureNone();
        _completion = RestCompletion.FileDownload;
        _fileDownload = result;
    }

    /// <summary>Answers with a problem. The runtime maps reserved types and undeclared statuses to 500.</summary>
    /// <param name="problem">The problem the handler raised.</param>
    public void CompleteProblem(Problem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        EnsureNone();
        _completion = RestCompletion.Problem;
        _problem = problem;
    }

    /// <summary>
    /// Answers with a protocol problem from spec/session.md section 6.2 (for generated decode and validation
    /// failures). A problem that is not an exact row of the section 6.2 table (type, title, status, <c>errors</c> for
    /// <c>validation</c> only, and a <c>detail</c> only as a reason code of <c>invalid-data</c>) maps to 500
    /// <c>internal-error</c>.
    /// </summary>
    /// <param name="problem">The protocol problem.</param>
    public void CompleteProtocolProblem(Problem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        EnsureNone();
        _completion = RestCompletion.ProtocolProblem;
        _problem = problem;
    }

    internal static IAsyncEnumerable<ReadOnlyMemory<byte>> EmptyRequestFrames =>
        EmptyFrames.Instance;

    internal RestCompletion Completion => _completion;

    internal ReadOnlyMemory<byte> UnaryPayload => _unary ?? ReadOnlyMemory<byte>.Empty;

    internal IAsyncEnumerable<ReadOnlyMemory<byte>>? ServerStream => _stream;

    internal TransferFile? FileDownload => _fileDownload;

    internal Problem? Problem => _problem;

    private void EnsureNone()
    {
        if (_completion != RestCompletion.None)
        {
            throw new InvalidOperationException("The REST invocation has already completed.");
        }
    }

    private sealed class EmptyFrames : IAsyncEnumerable<ReadOnlyMemory<byte>>
    {
        internal static readonly EmptyFrames Instance = new();

        public IAsyncEnumerator<ReadOnlyMemory<byte>> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        ) => EmptyEnumerator.Instance;

        private sealed class EmptyEnumerator : IAsyncEnumerator<ReadOnlyMemory<byte>>
        {
            internal static readonly EmptyEnumerator Instance = new();

            public ReadOnlyMemory<byte> Current => ReadOnlyMemory<byte>.Empty;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public ValueTask<bool> MoveNextAsync() => new(false);
        }
    }
}

internal enum RestCompletion
{
    None = 0,
    Unary = 1,
    ServerStream = 2,
    Problem = 3,
    ProtocolProblem = 4,
    FileDownload = 5,
}
