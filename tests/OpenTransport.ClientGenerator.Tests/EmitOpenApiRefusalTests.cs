// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// <c>emit-openapi</c> runs the catalog check first (#89): every catalog of <c>conformance/catalog/refusals.json</c> is
/// refused with the findings of the generator, writes no document, and returns at once. Nothing reaches the emitter that
/// the generator would refuse, so a generic that expands for ever, a type expression nested too deep or a fractional
/// number cannot hang or crash it.
/// </summary>
[NotInParallel]
internal sealed class EmitOpenApiRefusalTests
{
    // The bound ends a call that would never return, and it is CPU time (#226): a case that loops spends its budget however
    // fast the host is, and a case that is only starved of CPU by a busy host spends none. A case takes well under a second
    // of CPU, so the budget is far above what one needs. The class runs alone, so the CPU of the process is the CPU of the case.
    private static readonly TimeSpan CpuBudget = TimeSpan.FromSeconds(30);

    [Test]
    public void EveryRefusedCatalogIsRefusedByEmitOpenApiAtOnceAndWritesNothing()
    {
        var path = Path.Combine(SpecLocator.Find(), "conformance", "catalog", "refusals.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var folder = Workspace.TempFolder("emit-openapi-refusals");
        try
        {
            var failures = new List<string>();
            var count = 0;
            foreach (var item in document.RootElement.GetProperty("cases"u8).EnumerateArray())
            {
                count++;
                var id = item.GetProperty("id"u8).GetString()!;
                var text = item.TryGetProperty("catalogText"u8, out var raw)
                    ? raw.GetString()!
                    : item.GetProperty("catalog"u8).GetRawText();
                var catalog = Path.Combine(folder, "refused.catalog.json");
                var output = Path.Combine(folder, "refused.openapi.json");
                File.WriteAllText(catalog, text);
                File.Delete(output);

                var result = (Code: -1, Error: string.Empty);
                var outcome = CpuBound.Run(
                    () =>
                    {
                        using var stdout = new StringWriter();
                        using var stderr = new StringWriter();
                        var exit = GeneratorCli.Run(
                            ["emit-openapi", "--catalog", catalog, "--output", output],
                            stdout,
                            stderr,
                            folder
                        );
                        result = (exit, stderr.ToString());
                    },
                    CpuBudget
                );
                if (outcome != CpuBound.Outcome.Finished)
                {
                    failures.Add(
                        id
                            + ": no answer within "
                            + CpuBudget.TotalSeconds
                            + " s of CPU ("
                            + outcome
                            + ")"
                    );
                    // The thread still spends CPU and uses the files of this case: the run ends here, one failure is the answer.
                    break;
                }

                if (result.Code != GeneratorCli.REFUSED)
                {
                    failures.Add(id + ": exit " + result.Code + ": " + result.Error.Trim());
                }
                else if (result.Error.Contains("OTG0014", StringComparison.Ordinal))
                {
                    // OTG0014 is the emitter's own refusal: the check of the generator did not come first.
                    failures.Add(
                        id + ": refused by the emitter, not by the check: " + result.Error.Trim()
                    );
                }
                else if (File.Exists(output))
                {
                    failures.Add(id + ": a document was written");
                }
            }

            Expect.That(failures.Count == 0, string.Join("\n", failures.Take(20)));
            Expect.That(count == 572, "refusals.json holds " + count + " cases");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// The check comes first and passes what the generator accepts: the spec's accepted catalogs (anonymous operations,
    /// a session-only hub, a duplex hub, client defaults) are emitted, exit 0 and a document.
    /// </summary>
    [Test]
    [Arguments("anonymous")]
    [Arguments("client-defaults")]
    [Arguments("duplex-hub")]
    [Arguments("minimal")]
    [Arguments("objects")]
    [Arguments("rich")]
    [Arguments("session-only-hub")]
    public void AnAcceptedCatalogIsStillEmitted(string name)
    {
        var folder = Workspace.TempFolder("emit-openapi-accepted");
        try
        {
            var output = Path.Combine(folder, "accepted.openapi.json");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var catalog = Path.Combine(folder, name + ".catalog.json");
            File.WriteAllBytes(catalog, Workspace.SpecCatalog(name));
            var exit = GeneratorCli.Run(
                ["emit-openapi", "--catalog", catalog, "--output", output],
                stdout,
                stderr,
                folder
            );
            Expect.That(exit == GeneratorCli.OK, stderr.ToString());
            Expect.That(File.Exists(output), "no document was written");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
