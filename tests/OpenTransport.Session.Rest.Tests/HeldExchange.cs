// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// One request served without a server, whose transport a test can stop: a write of the response body stays in flight
/// until <see cref="Release"/> or <see cref="Abort"/>, as with a peer that does not read.
/// </summary>
internal sealed class HeldExchange
    : Stream,
        IHttpResponseFeature,
        IHttpResponseBodyFeature,
        IHttpRequestLifetimeFeature,
        IHttpMinRequestBodyDataRateFeature,
        IDisposable
{
    private readonly MemoryStream _taken = new();
    private readonly CancellationTokenSource _aborted = new();
    private readonly Lock _gate = new();
    private TaskCompletionSource? _held;
    private readonly TaskCompletionSource _over = Signal();
    private bool _started;
    private bool _completed;
    private int _statusCode = StatusCodes.Status200OK;

    internal HeldExchange(string method, string path, string? token, bool kestrel = true)
    {
        Context = new DefaultHttpContext();
        Context.Features.Set<IHttpResponseFeature>(this);
        Context.Features.Set<IHttpResponseBodyFeature>(this);
        Context.Features.Set<IHttpRequestLifetimeFeature>(this);
        if (kestrel)
        {
            Context.Features.Set<IHttpMinRequestBodyDataRateFeature>(this);
        }
        Context.Request.Method = method;
        Context.Request.Path = path;
        Context.Request.Headers.Accept =
            method == "GET" ? "application/json" : "application/vnd.opentransport.json-frames";
        if (method == "POST")
        {
            Context.Request.ContentType = "application/json";
            Context.Request.Body = new MemoryStream("{}"u8.ToArray());
        }

        if (token is not null)
        {
            Context.Request.Headers.Authorization = "Bearer " + token;
        }

        RequestAborted = _aborted.Token;
    }

    internal DefaultHttpContext Context { get; }

    internal bool Aborted { get; private set; }

    /// <summary>Aborted before the response was complete: the client did not get all of it.</summary>
    internal bool Truncated { get; private set; }

    /// <summary>Completes when the response is complete or aborted.</summary>
    internal Task Over => _over.Task;

    /// <summary>Completes when a write meets the held transport.</summary>
    internal TaskCompletionSource WriteHeld { get; private set; } = Signal();

    /// <summary>The body bytes the transport took.</summary>
    internal byte[] Taken
    {
        get
        {
            lock (_gate)
            {
                return _taken.ToArray();
            }
        }
    }

    public CancellationToken RequestAborted { get; set; }

    public MinDataRate? MinDataRate { get; set; }

    // As Kestrel: the status and the headers cannot change once the response has started.
    public int StatusCode
    {
        get => _statusCode;
        set =>
            _statusCode = _started
                ? throw new InvalidOperationException("The response has started.")
                : value;
    }

    public string? ReasonPhrase { get; set; }

    public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

    Stream IHttpResponseFeature.Body { get; set; } = Null;

    public bool HasStarted => _started;

    Stream IHttpResponseBodyFeature.Stream => this;

    public PipeWriter Writer => PipeWriter.Create(this);

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal void Hold()
    {
        lock (_gate)
        {
            _held = Signal();
            WriteHeld = Signal();
        }
    }

    internal void Release()
    {
        TaskCompletionSource? held;
        lock (_gate)
        {
            held = _held;
            _held = null;
        }

        held?.TrySetResult();
    }

    public void Abort()
    {
        Aborted = true;
        Truncated |= !_completed;
        _aborted.Cancel();
        _over.TrySetResult();
        Release();
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        _started = true;
        ((HeaderDictionary)Headers).IsReadOnly = true;
        var copy = buffer.ToArray();
        Task? held;
        lock (_gate)
        {
            held = _held?.Task;
        }

        if (held is not null)
        {
            WriteHeld.TrySetResult();
            await held.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
        {
            if (!Aborted)
            {
                _taken.Write(copy);
            }
        }
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public void OnStarting(Func<object, Task> callback, object state) { }

    public void OnCompleted(Func<object, Task> callback, object state) { }

    public void DisableBuffering() { }

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SendFileAsync(
        string path,
        long offset,
        long? count,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException();

    public Task CompleteAsync()
    {
        _completed = !Aborted;
        _over.TrySetResult();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _taken.Dispose();
            _aborted.Dispose();
        }

        base.Dispose(disposing);
    }

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
