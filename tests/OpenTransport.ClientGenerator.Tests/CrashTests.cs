// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Every unhandled path is a finding with a code and a non-zero exit, never a stack trace (review round 1, B2). The inputs
/// are the ledger's: integers above the int range and a NUL in a path.
/// </summary>
internal sealed class CrashTests
{
    private const string BIG = "99999999999999999999";

    private static string Catalog(string member, string tag = "0") =>
        $$"""
            { "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "A", "entry": "object", "members": [ {{member}} ] },
                { "name": "U", "entry": "union", "cases": [ { "id": "b", "type": "B", "tag": {{tag}} } ] },
                { "name": "B", "entry": "object", "parent": "U", "members": [] } ],
              "services": [] }
            """;

    [Test]
    [Arguments(
        $$"""{ "name": "a", "type": "int32", "position": {{BIG}} }""",
        "invalid-position",
        "/types/0/members/0/position"
    )]
    [Arguments(
        $$"""{ "name": "a", "type": "int32", "position": 0, "order": {{BIG}} }""",
        "schema",
        "/types/0/members/0/order"
    )]
    [Arguments(
        """{ "name": "a", "type": "int32", "position": 0 }""",
        "union-tag",
        "/types/1/cases/0/tag",
        BIG
    )]
    public void AnIntegerAboveTheIntRangeIsAFindingAtItsPointer(
        string member,
        string code,
        string path,
        string tag = "0"
    )
    {
        var result = CatalogReader.Read(Encoding.UTF8.GetBytes(Catalog(member, tag)));
        Expect.That(result.Model is null, "the catalog is refused");
        Expect.That(
            result.Findings.Any(f => f.Code == code && f.Path == path),
            string.Join("; ", result.Findings.Select(f => f.Code + " " + f.Path))
        );
    }

    private static (int Exit, string Output, string Error) Run(
        string folder,
        string config,
        params string[] extra
    )
    {
        File.WriteAllText(Path.Combine(folder, "g.json"), config);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = GeneratorCli.Run(
            ["generate", "--config", "g.json", .. extra],
            output,
            error,
            folder
        );
        return (exit, output.ToString(), error.ToString());
    }

    [Test]
    public void ANulInAConfigPathIsAConfigFindingWithExitTwo()
    {
        var folder = Workspace.TempFolder("nul");
        try
        {
            foreach (var key in new[] { "catalog", "output" })
            {
                var config =
                    key == "catalog"
                        ? """{ "catalog": "c\u0000x", "output": "o", "namespace": "A" }"""
                        : """{ "catalog": "c.json", "output": "o\u0000x", "namespace": "A" }""";
                var result = Run(folder, config);
                Expect.That(
                    result.Exit == GeneratorCli.USAGE,
                    key + ": exit " + result.Exit + " " + result.Error
                );
                Expect.That(
                    result.Error.Contains($"#/{key}: error OTG0002:", StringComparison.Ordinal),
                    result.Error
                );
                Expect.That(
                    !result.Error.Contains(" at ", StringComparison.Ordinal),
                    "a stack frame: " + result.Error
                );
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AnUnexpectedExceptionIsAnInternalErrorFindingWithoutAStackTrace()
    {
        var folder = Workspace.TempFolder("internal");
        try
        {
            using var error = new StringWriter();
            var exit = GeneratorCli.ReportInternalError(
                new InvalidOperationException("the writer broke"),
                false,
                error,
                folder
            );
            Expect.That(exit == GeneratorCli.REFUSED, "a non-zero exit: " + exit);
            var text = error.ToString();
            Expect.That(
                text.Contains(
                    "error OTG0005: internal-error: InvalidOperationException: the writer broke",
                    StringComparison.Ordinal
                ),
                text
            );
            Expect.That(
                !text.Contains("   at ", StringComparison.Ordinal),
                "a stack frame reached the terminal: " + text
            );
            Expect.That(
                !File.Exists(Path.Combine(folder, "opentransport-gen.log")),
                "no log without --verbose"
            );

            using var verboseError = new StringWriter();
            string thrown;
            try
            {
                throw new InvalidOperationException("with a stack");
            }
            catch (InvalidOperationException e)
            {
                exit = GeneratorCli.ReportInternalError(e, true, verboseError, folder);
                thrown = e.StackTrace!;
            }

            Expect.That(
                exit != 0 && !verboseError.ToString().Contains("   at ", StringComparison.Ordinal),
                "verbose still prints no frame"
            );
            var log = Path.Combine(folder, "opentransport-gen.log");
            Expect.That(
                File.Exists(log)
                    && File.ReadAllText(log).Contains("   at ", StringComparison.Ordinal),
                "the stack is in the log with --verbose"
            );
            Expect.That(
                File.ReadAllText(log)
                    .Contains(thrown.Split('\n')[0].Trim(), StringComparison.Ordinal),
                "the log holds the stack"
            );
            Expect.That(
                verboseError.ToString().Contains("opentransport-gen.log", StringComparison.Ordinal),
                "the finding names the log"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void AKnownExceptionTypeIsAFindingNotAnInternalError()
    {
        var folder = Workspace.TempFolder("known");
        try
        {
            File.WriteAllBytes(
                Path.Combine(folder, "notes.catalog.json"),
                Workspace.GoldenCatalog("notes")
            );
            File.WriteAllText(
                Path.Combine(folder, "blocker"),
                "a file where the output folder should be"
            );
            var result = Run(
                folder,
                """{ "catalog": "notes.catalog.json", "output": "blocker", "namespace": "A" }"""
            );
            Expect.That(result.Exit == GeneratorCli.IO, "exit " + result.Exit + result.Error);
            Expect.That(
                result.Error.Contains("error OTG0003:", StringComparison.Ordinal)
                    && !result.Error.Contains("   at ", StringComparison.Ordinal),
                result.Error
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
