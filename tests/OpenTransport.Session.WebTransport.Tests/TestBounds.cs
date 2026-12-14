// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>The bound on every wait in this project. A wait that passes it fails with the operation's name.</summary>
internal static class TestBounds
{
    internal const int Seconds = 20;

    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(Seconds);

    internal static async Task Within(this Task task, string what)
    {
        try
        {
            await task.WaitAsync(Limit).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{what} did not finish within {Seconds} s.", ex);
        }
    }

    internal static async Task<T> Within<T>(this Task<T> task, string what)
    {
        try
        {
            return await task.WaitAsync(Limit).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{what} did not finish within {Seconds} s.", ex);
        }
    }

    internal static Task Within(this ValueTask task, string what) => task.AsTask().Within(what);

    internal static Task<T> Within<T>(this ValueTask<T> task, string what) =>
        task.AsTask().Within(what);

    internal static Task Bound(
        this Task task,
        [CallerArgumentExpression(nameof(task))] string what = ""
    ) => task.Within(what);

    internal static Task<T> Bound<T>(
        this Task<T> task,
        [CallerArgumentExpression(nameof(task))] string what = ""
    ) => task.Within(what);

    internal static Task Bound(
        this ValueTask task,
        [CallerArgumentExpression(nameof(task))] string what = ""
    ) => task.Within(what);

    internal static Task<T> Bound<T>(
        this ValueTask<T> task,
        [CallerArgumentExpression(nameof(task))] string what = ""
    ) => task.Within(what);
}
