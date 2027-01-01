// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-328 and section 12: the operation message limit of a <c>file-download</c> and a <c>file-upload</c> is the server
/// option <c>fileMessageLimitBytes</c>, 4 MiB by default, which a server may lower to the floor of 98,304 bytes and never
/// raise. A value outside that range is refused before the server serves.
/// </summary>
internal sealed class FileMessageLimitOptionTests
{
    private const int FourMebibytes = 4 * 1024 * 1024;
    private const int Floor = 98_304;

    [Test]
    public void OtSes328_TheDefaultIsFourMebibytes()
    {
        Expect.That(
            new SessionOptions().FileMessageLimitBytes == FourMebibytes,
            $"{new SessionOptions().FileMessageLimitBytes}"
        );
    }

    [Test]
    public void OtSes328_TheFloorAndTheCeilingAreAccepted()
    {
        new SessionOptions { FileMessageLimitBytes = Floor }.Validate();
        new SessionOptions { FileMessageLimitBytes = FourMebibytes }.Validate();
    }

    [Test]
    public void OtSes328_AValueBelowTheFloorOrAboveTheCeilingIsRefusedBeforeServe()
    {
        int[] refused = [Floor - 1, 0, -1, int.MinValue, FourMebibytes + 1, int.MaxValue];
        foreach (var value in refused)
        {
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                new SessionOptions { FileMessageLimitBytes = value }.Validate()
            );
            var pair = new MemoryDuplexPair();
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                _ = new SessionServer(
                    pair.Server,
                    new SessionOptions { FileMessageLimitBytes = value },
                    new FixtureValidator(),
                    new DeskCatalog()
                )
            );
        }
    }

    [Test]
    public void OtSes328_WithRateLimiterKeepsTheFileMessageLimit()
    {
        var copied = new SessionOptions { FileMessageLimitBytes = Floor }.WithRateLimiter(null);
        Expect.That(
            copied.FileMessageLimitBytes == Floor,
            $"the copy has {copied.FileMessageLimitBytes}"
        );
    }

    /// <summary>
    /// The two <c>option</c> steps of <c>limits.json</c> that name <c>fileMessageLimitBytes</c>: the value of the step is
    /// refused at construction, or accepted, as its <c>expect</c> says. The values come from the scenario file.
    /// </summary>
    [Test]
    [Arguments("file-message-limit-below-the-floor-refused")]
    [Arguments("file-message-limit-at-the-floor-accepted")]
    public async Task OtSes328_TheOptionStepOfTheScenarioIsRefusedOrAccepted(string id)
    {
        var bytes = await File.ReadAllBytesAsync(
                Path.Combine(SpecLocator.Find(), "conformance", "scenarios", "limits.json")
            )
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var steps = document
            .RootElement.GetProperty("scenarios")
            .EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == id)
            .GetProperty("steps")
            .EnumerateArray()
            .Where(s =>
                s.TryGetProperty("option", out var option)
                && option.GetString() == "fileMessageLimitBytes"
            )
            .ToList();
        Expect.That(steps.Count == 1, $"{id} has {steps.Count} fileMessageLimitBytes steps");

        var value = steps[0].GetProperty("value").GetInt32();
        var expect = steps[0].GetProperty("expect").GetString();
        var options = new SessionOptions { FileMessageLimitBytes = value };
        if (expect == "refused")
        {
            var pair = new MemoryDuplexPair();
            Expect.Throws<ArgumentOutOfRangeException>(() =>
                _ = new SessionServer(
                    pair.Server,
                    options,
                    new FixtureValidator(),
                    new DeskCatalog()
                )
            );
        }
        else
        {
            options.Validate();
        }
    }
}
