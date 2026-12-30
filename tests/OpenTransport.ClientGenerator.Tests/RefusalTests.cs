// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The catalog reader against <c>conformance/catalog/refusals.json</c>: one refused catalog per rule, and the findings
/// (code and JSON pointer, all of them and no others) every reader reports. The semantic rules of services, hubs and
/// operations belong to the client generator (S7b, open point S7-Q6): a case that expects one of those is checked for
/// the findings of the part this phase reads, and is listed by id so the partition is visible.
/// </summary>
internal sealed class RefusalTests
{
    private sealed record Case(
        string Id,
        string Text,
        IReadOnlyList<(string Code, string Path)> Expected
    );

    private static List<Case> Load(out JsonDocument document)
    {
        var path = Path.Combine(SpecLocator.Find(), "conformance", "catalog", "refusals.json");
        document = JsonDocument.Parse(File.ReadAllBytes(path));
        var cases = new List<Case>();
        foreach (var item in document.RootElement.GetProperty("cases"u8).EnumerateArray())
        {
            var text = item.TryGetProperty("catalogText"u8, out var raw)
                ? raw.GetString()!
                : item.GetProperty("catalog"u8).GetRawText();
            cases.Add(
                new Case(
                    item.GetProperty("id"u8).GetString()!,
                    text,
                    [
                        .. item.GetProperty("expect"u8)
                            .EnumerateArray()
                            .Select(f =>
                                (
                                    f.GetProperty("code"u8).GetString()!,
                                    f.GetProperty("path"u8).GetString()!
                                )
                            ),
                    ]
                )
            );
        }

        return cases;
    }

    /// <summary>The cases of <c>refusals.json</c> at the spec commit of <c>build/spec-pin.txt</c>.</summary>
    private const int SpecCases = 572;

    /// <summary>
    /// C34 / D22 file-transfer refusal cases (OpenTransport.NET#279). This pin includes them; the reader does not
    /// accept <c>file-download</c> / <c>file-upload</c> until that issue. Each id is named so a new deferred case fails
    /// here instead of hiding in a mismatch.
    /// </summary>
    private static readonly HashSet<string> DeferredFileTransferCases = new(StringComparer.Ordinal)
    {
        "active-media-type.application-ecmascript",
        "active-media-type.application-javascript",
        "active-media-type.application-x-ecmascript",
        "active-media-type.application-x-javascript",
        "active-media-type.application-xml",
        "active-media-type.multipart-x-mixed-replace",
        "active-media-type.svg",
        "active-media-type.text-ecmascript",
        "active-media-type.text-html",
        "active-media-type.text-javascript-1-0",
        "active-media-type.text-javascript-1-1",
        "active-media-type.text-javascript-1-2",
        "active-media-type.text-javascript-1-3",
        "active-media-type.text-javascript-1-4",
        "active-media-type.text-javascript-1-5",
        "active-media-type.text-javascript-inline",
        "active-media-type.text-jscript",
        "active-media-type.text-livescript",
        "active-media-type.text-x-ecmascript",
        "active-media-type.text-x-javascript",
        "active-media-type.text-xml",
        "active-media-type.text-xsl",
        "active-media-type.xhtml",
        "active-media-type.xml-suffix",
        "file-count-range.max-below-min",
        "file-count-range.min-above-the-default-max",
        "file-limit-range.one-below-the-largest-int64",
        "file-limit-range.total-below-the-file-limit",
        "invalid-method.file-download-on-delete",
        "invalid-method.file-download-on-patch",
        "invalid-method.file-upload-on-delete",
        "invalid-method.file-upload-on-get",
        "invalid-method.file-upload-on-patch",
        "invalid-transports.file-download-outside-a-hub-without-rest",
        "media-types-order.descending",
        "request-not-allowed.file-download-on-get",
        "request-required.file-download-on-post",
        "reserved-parameter-name.file-of-a-file-upload",
        "reserved-parameter-name.files-of-a-file-upload",
        "schema.disposition-on-a-file-upload",
        "schema.disposition-unknown",
        "schema.file-download-in-1-0",
        "schema.file-download-with-a-response",
        "schema.file-download-without-a-file",
        "schema.file-key-on-a-unary-in-1-0",
        "schema.file-on-a-unary",
        "schema.file-upload-in-1-0",
        "schema.file-upload-without-a-file",
        "schema.file-upload-without-a-response",
        "schema.max-bytes-one-past-int64",
        "schema.max-bytes-zero",
        "schema.max-files-one-past-int32",
        "schema.media-type-repeated",
        "schema.media-type-wildcard",
        "schema.media-type-with-a-parameter",
        "schema.media-type-with-an-upper-case-letter",
        "schema.media-types-empty",
        "schema.min-files-zero",
        "schema.upload-key-on-a-file-download",
    };

    [Test]
    public void EveryRefusedCatalogIsRefusedWithItsFindings()
    {
        var cases = Load(out var document);
        using (document)
        {
            Expect.That(
                cases.Count == SpecCases,
                $"refusals.json holds {cases.Count} cases, expected {SpecCases} at spec commit {SpecPin.Read()}"
            );
            var failures = new List<string>();
            var exact = 0;
            var deferred = 0;
            foreach (var c in cases)
            {
                if (DeferredFileTransferCases.Contains(c.Id))
                {
                    deferred++;
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(c.Text);
                var byDefault = CatalogReader
                    .Read(bytes)
                    .Findings.Select(f => (f.Code, f.Path))
                    .ToList();
                var ignored = CatalogReader
                    .Read(bytes, ServicesMode.Ignored)
                    .Findings.Select(f => (f.Code, f.Path))
                    .ToList();
                if (!byDefault.SequenceEqual(c.Expected))
                {
                    failures.Add(
                        $"{c.Id}: expected [{string.Join(", ", c.Expected)}], got [{string.Join(", ", byDefault)}]"
                    );
                    continue;
                }

                var remaining = c.Expected.Where(f => ignored.Contains(f)).ToList();
                if (!ignored.SequenceEqual(remaining))
                {
                    failures.Add(
                        $"{c.Id}: ignoring services [{string.Join(", ", ignored)}] (expected remaining [{string.Join(", ", remaining)}])"
                    );
                    continue;
                }

                exact++;
            }

            var missingDeferred = DeferredFileTransferCases
                .Where(id => cases.All(c => c.Id != id))
                .Order(StringComparer.Ordinal)
                .ToList();
            Expect.That(
                missingDeferred.Count == 0,
                "deferred file-transfer ids missing from refusals.json: "
                    + string.Join(", ", missingDeferred)
            );
            Console.WriteLine(
                $"refusals.json: {cases.Count} cases, {exact} refused with exactly their findings, {deferred} deferred (C34/#279)"
            );
            Expect.That(failures.Count == 0, string.Join("\n", failures));
            Expect.That(
                exact == SpecCases - DeferredFileTransferCases.Count,
                $"{exact} of {SpecCases - DeferredFileTransferCases.Count}"
            );
            Expect.That(deferred == DeferredFileTransferCases.Count, $"{deferred} deferred");
        }
    }

    [Test]
    public void EveryCaseIsRefusedByTheCommandLineWithExitOne()
    {
        var cases = Load(out var document);
        using (document)
        {
            var folder = Workspace.TempFolder("refusals");
            try
            {
                var failures = new List<string>();
                foreach (var c in cases)
                {
                    if (DeferredFileTransferCases.Contains(c.Id))
                    {
                        continue;
                    }

                    File.WriteAllText(Path.Combine(folder, "c.json"), c.Text);
                    foreach (var mode in new[] { "generate", "check" })
                    {
                        using var output = new StringWriter();
                        using var error = new StringWriter();
                        var exit = GeneratorCli.Run(
                            [mode, "--catalog", "c.json", "--output", "o", "--namespace", "A"],
                            output,
                            error,
                            folder
                        );
                        var codes = System
                            .Text.RegularExpressions.Regex.Matches(
                                error.ToString(),
                                @" error ([a-z-]+):"
                            )
                            .Select(m => m.Groups[1].Value)
                            .ToList();
                        var allowed = c
                            .Expected.Select(f => f.Code)
                            .ToHashSet(StringComparer.Ordinal);
                        if (
                            exit != GeneratorCli.REFUSED
                            || output.ToString().Contains("accepted", StringComparison.Ordinal)
                            || Directory.Exists(Path.Combine(folder, "o"))
                            || codes.Count == 0
                            || codes.Any(code => !allowed.Contains(code))
                        )
                        {
                            failures.Add($"{c.Id} ({mode}): exit {exit}: {output}{error}");
                        }
                    }
                }

                Expect.That(
                    failures.Count == 0,
                    string.Join("\n", failures.Take(10)) + $"\n{failures.Count} failures"
                );
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Test]
    [Arguments("minimal")]
    [Arguments("objects")]
    [Arguments("rich")]
    public void TheFixtureCatalogsAreAccepted(string name)
    {
        var result = CatalogReader.Read(Workspace.SpecCatalog(name));
        Expect.That(
            result.Model is not null && result.Findings.Count == 0,
            string.Join("; ", result.Findings.Select(f => $"{f.Code} {f.Path} {f.Message}"))
        );
    }

    [Test]
    public void IntegersAreReadLosslessly()
    {
        var model = Workspace.Accept(Workspace.SpecCatalog("rich"));
        var mask = model.Enums.Single(e => e.Name == "Mask64");
        Expect.That(
            mask.Members.Single(m => m.Name == "high").Value
                == BigInteger.Parse("9223372036854775808"u8, CultureInfo.InvariantCulture),
            "Mask64.high"
        );
        Expect.That(
            mask.Members.Single(m => m.Name == "all").Value
                == BigInteger.Parse("18446744073709551615"u8, CultureInfo.InvariantCulture),
            "Mask64.all"
        );
        var edge = model.Enums.Single(e => e.Name == "Edge");
        Expect.That(
            edge.Members.Select(m => m.Value)
                .SequenceEqual([
                    BigInteger.Parse("9007199254740992"u8, CultureInfo.InvariantCulture),
                    BigInteger.Parse("9007199254740993"u8, CultureInfo.InvariantCulture),
                ]),
            "two values that are one double apart stay two values"
        );
    }
}
