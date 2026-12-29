// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
namespace OpenTransport.Session;

/// <summary>
/// The one count of bytes a session has buffered, received and still queued to send (section 12, OT-SES-950).
/// A release that would go below zero fails; it does not clamp.
/// </summary>
internal interface ISessionBuffer
{
    /// <summary>Bytes currently held against the cap.</summary>
    int Held { get; }

    /// <summary>Reserves <paramref name="bytes"/> when the cap allows. Zero bytes succeed and hold nothing.</summary>
    bool TryHold(int bytes);

    /// <summary>Returns <paramref name="bytes"/> reserved by <see cref="TryHold"/>.</summary>
    void Release(int bytes);
}

/// <summary>The session cap used when no transport buffer is shared in.</summary>
internal sealed class LocalSessionBuffer : ISessionBuffer
{
    private readonly int _cap;
    private readonly object _gate = new();
    private int _held;

    internal LocalSessionBuffer(int cap) => _cap = cap;

    public int Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    public bool TryHold(int bytes)
    {
        if (bytes == 0)
        {
            return true;
        }

        if (bytes < 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (_held > _cap - bytes)
            {
                return false;
            }

            _held += bytes;
            return true;
        }
    }

    public void Release(int bytes)
    {
        if (bytes == 0)
        {
            return;
        }

        if (bytes < 0)
        {
            throw new System.ArgumentOutOfRangeException(
                nameof(bytes),
                "A session buffer release is never negative."
            );
        }

        lock (_gate)
        {
            if (_held < bytes)
            {
                throw new System.InvalidOperationException(
                    "The session buffer budget was released twice."
                );
            }

            _held -= bytes;
        }
    }
}
