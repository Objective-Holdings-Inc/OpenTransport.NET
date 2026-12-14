// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.OpenApi.Tests;

/// <summary>
/// <c>OpenApiEmitter.Emit</c> called directly has not been through the check that <c>emit-openapi</c> runs first, and
/// closing templates must stop for any input: after 512 closed uses of one use site (OT-CAT-022), without a frame of the
/// stack for every link of a chain of closings (#159). A closed use that the check accepts is not refused.
/// </summary>
internal sealed class ClosingBoundsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    // A template that closes the next with two distinct arguments at every step has 2^k closed types. Fourteen steps are
    // 16,384 types for an emitter that does not stop: a run that ends in seconds and says it was not refused.
    private const int Steps = 14;

    /// <summary>The 513th closed type of one use site is refused (<c>generic-instantiation-limit</c>), however it came.</summary>
    [Test]
    public void ABranchingChainOfTemplatesIsRefusedAtTheLimitOfAUseSite()
    {
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        foreach (var wrap in new[] { "Wrap", "Wrap2" })
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "{{wrap}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T" }] },"""
            );
        }

        for (var i = 1; i < Steps; i++)
        {
            var next = "B" + (i + 1).ToString(CultureInfo.InvariantCulture);
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "B{{i}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "left", "type": "{{next}}<Wrap<T>>" }, { "name": "right", "type": "{{next}}<Wrap2<T>>" }] },"""
            );
        }

        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "B{{Steps}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T" }] } ], "closedUses": ["B1<int32>"] }"""
        );

        var outcome = Run(catalog.ToString(), stackBytes: 0);

        Expect.That(outcome.Done, "no answer in " + Bound.TotalSeconds + " s");
        Expect.That(
            outcome.Error is OpenApiException e
                && e.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
            "the emitter " + (outcome.Error?.GetType().Name ?? "wrote a document")
        );
    }

    /// <summary>
    /// A chain of 512 closings, each through 62 levels of list, is a catalog the check accepts: it is emitted, on a stack of
    /// 1 MB, where a recursion that spends a frame for each link and each level would not fit. The 513th closing of the
    /// use site is refused (OT-CAT-022).
    /// </summary>
    [Test]
    [Arguments(512, true)]
    [Arguments(513, false)]
    public void AChainOfClosingsIsEmittedUpToTheLimitWithoutSpendingTheStack(
        int links,
        bool accepted
    )
    {
        const int Levels = 62;
        var lists = string.Concat(Enumerable.Repeat("list<", Levels));
        var ends = new string('>', Levels);
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        for (var i = 1; i < links; i++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "T{{i}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "next", "type": "{{lists}}T{{i + 1}}<T>{{ends}}" }] },"""
            );
        }

        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "T{{links}}", "entry": "object", "parameters": ["T"], "members": [{ "name": "value", "type": "T" }] } ], "closedUses": ["T1<int32>"] }"""
        );

        var outcome = Run(catalog.ToString(), stackBytes: 1024 * 1024);

        Expect.That(outcome.Done, "no answer in " + Bound.TotalSeconds + " s");
        if (accepted)
        {
            Expect.That(
                outcome.Error is null,
                "the emitter refused the catalog: " + (outcome.Error?.Message ?? "")
            );
        }
        else
        {
            Expect.That(
                outcome.Error is OpenApiException e
                    && e.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
                "the emitter " + (outcome.Error?.GetType().Name ?? "wrote a document")
            );
        }
    }

    /// <summary>
    /// A template whose parent closes the next with its argument twice (<c>Pi&lt;V,U&gt;</c> has the parent
    /// <c>Pi+1&lt;Pair&lt;V,V&gt;,U&gt;</c>) doubles the argument at every level of the chain while the template is emitted
    /// with its own parameter open. The emitter holds that expression to the 1,024 parts of OT-CAT-022 too, before it asks
    /// whether it is open: it refuses it, and does not walk the doubling text at every level.
    /// </summary>
    [Test]
    public void AParentChainThatDoublesItsArgumentIsRefusedAtTheLimitOfParts()
    {
        const int Levels = 14;
        var catalog = new StringBuilder(
            """{ "format": "1.0", "info": { "title": "t", "version": "1" }, "types": [ """
        );
        catalog.Append(
            """{ "name": "Pair", "entry": "object", "parameters": ["A", "B"], "members": [{ "name": "a", "type": "A" }, { "name": "b", "type": "B" }] },"""
        );
        catalog.Append(
            """{ "name": "D", "entry": "object", "parameters": ["U"], "parent": "P0<Pair<int32,int32>,U>", "members": [] },"""
        );
        for (var i = 0; i < Levels; i++)
        {
            catalog.Append(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "P{{i}}", "entry": "object", "parameters": ["V", "U"], "parent": "P{{i + 1}}<Pair<V,V>,U>", "members": [] },"""
            );
        }

        catalog.Append(
            CultureInfo.InvariantCulture,
            $$"""{ "name": "P{{Levels}}", "entry": "object", "parameters": ["V", "U"], "members": [{ "name": "u", "type": "U" }] } ] }"""
        );

        var outcome = Run(catalog.ToString(), stackBytes: 0);

        Expect.That(outcome.Done, "no answer in " + Bound.TotalSeconds + " s");
        Expect.That(
            outcome.Error is OpenApiException e
                && e.Message.Contains("generic-instantiation-limit", StringComparison.Ordinal),
            "the emitter " + (outcome.Error?.GetType().Name ?? "wrote a document")
        );
    }

    // A thread of its own, not the thread pool: a pool that other tests keep busy would delay the start and look like a hang,
    // and its stack is not the one this test sets.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asks what the emitter throws: the caller reports any exception by its type."
    )]
    private static (bool Done, Exception? Error) Run(string catalog, int stackBytes)
    {
        Exception? error = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    _ = OpenApiEmitter.Emit(catalog);
                }
                catch (Exception e)
                {
                    error = e;
                }
            },
            stackBytes
        )
        {
            IsBackground = true,
        };
        thread.Start();
        return thread.Join(Bound) ? (true, error) : (false, null);
    }
}
