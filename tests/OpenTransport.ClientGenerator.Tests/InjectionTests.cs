// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// Catalog free text never leaves its comment and never reaches the terminal raw (review round 1, B1), and the generator holds
/// the text to OT-CAT-011 exactly, never looser: only a line feed (and a tab) is a control character a text may hold, CR, NEL,
/// U+2028 and U+2029 are refused, and so are the format characters, private use, noncharacters and texts that are too long.
/// A line feed splits a comment, one <c>///</c> line each.
/// </summary>
internal sealed class InjectionTests
{
    private static string Json(string text) =>
        System.Text.Json.JsonSerializer.Serialize(text, JsonTextOptions);

    private static readonly System.Text.Json.JsonSerializerOptions JsonTextOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The free-text fields of <see cref="Catalog"/> and the pointer of each.</summary>
    private static readonly (string Kind, string Path, bool SingleLine)[] _fields =
    [
        ("title", "/info/title", true),
        ("type", "/types/0/description", false),
        ("member", "/types/0/members/0/description", false),
        ("obsolete", "/types/0/members/0/obsolete", false),
        ("enum", "/types/1/description", false),
        ("constant", "/types/1/members/0/description", false),
        ("constant obsolete", "/types/1/members/0/obsolete", false),
        ("union", "/types/2/description", false),
    ];

    /// <summary>A catalog whose free text is <paramref name="text"/> wherever the format has some.</summary>
    private static string Catalog(Func<string, string> text) =>
        $$"""
            { "format": "1.0", "info": { "title": {{Json(text("title"))}}, "version": "1.0" },
              "types": [
                { "name": "Evil", "entry": "object", "description": {{Json(
                text("type")
            )}}, "members": [
                  { "name": "a", "type": "int32", "position": 0, "description": {{Json(
                text("member")
            )}}, "obsolete": {{Json(text("obsolete"))}} },
                  { "name": "b", "type": "int32", "position": 1 } ] },
                { "name": "Lvl", "entry": "enum", "underlying": "uint8", "description": {{Json(
                text("enum")
            )}}, "members": [
                  { "name": "one", "value": 1, "description": {{Json(
                text("constant")
            )}}, "obsolete": {{Json(text("constant obsolete"))}} } ] },
                { "name": "Shp", "entry": "union", "description": {{Json(
                text("union")
            )}}, "cases": [ { "id": "sq", "type": "Sq", "tag": 0 } ] },
                { "name": "Sq", "entry": "object", "parent": "Shp", "members": [] }
              ],
              "services": [] }
            """;

    private static string Plain(string kind) => "text of " + kind;

    /// <summary>Code that would follow a line break if the text could end its comment line.</summary>
    private static string Payload(string terminator) =>
        terminator
        + "public sealed class InjectedType { }"
        + terminator
        + "public static int InjectedProperty { get { return 1; } }"
        + terminator
        + "public override string ToString() { return \"pwned\"; }"
        + terminator
        + "TwoInjected = 2,"
        + terminator
        + "///";

    private static string Chars(params int[] codePoints) =>
        string.Concat(codePoints.Select(char.ConvertFromUtf32));

    [Test]
    public void ALineFeedSplitsACommentAndNothingFollowingItLeavesTheComment()
    {
        var baseline = S2Compiler.Declarations(
            Workspace.Generate(Encoding.UTF8.GetBytes(Catalog(Plain)))
        );
        var evil = Catalog(kind => kind == "title" ? Plain(kind) : Plain(kind) + Payload("\n"));
        var files = Workspace.Generate(Encoding.UTF8.GetBytes(evil));
        var declared = S2Compiler.Declarations(files);
        var extra = declared.Except(baseline).Concat(baseline.Except(declared)).ToList();
        Expect.That(
            extra.Count == 0,
            "the text changed what the output declares: " + string.Join("; ", extra)
        );
        Expect.That(S2Compiler.Problems(files).Count == 0, "the output does not pass S2");
        var text = files.Single(f => f.Name == "Lvl.g.cs").Text;
        Expect.That(
            text.Split('\n')
                .All(l => !l.TrimStart().StartsWith("TwoInjected", StringComparison.Ordinal)),
            "an injected enum constant"
        );
        Expect.That(
            text.Split('\n')
                .Count(l =>
                    l.TrimEnd() is [.., ',']
                    && !l.TrimStart().StartsWith("///", StringComparison.Ordinal)
                ) == 1,
            "one constant"
        );
        foreach (var file in files)
        {
            foreach (
                var line in file
                    .Text.Split('\n')
                    .Where(l => l.TrimStart().StartsWith("///", StringComparison.Ordinal))
            )
            {
                Expect.That(
                    line.All(c => !FreeTextTerminator(c)),
                    file.Name + " holds a line terminator inside a documentation line"
                );
            }
        }
    }

    private static bool FreeTextTerminator(char c) =>
        c is '\r' or '\u0085' || c == (char)0x2028 || c == (char)0x2029;

    [Test]
    public void TheWriterSplitsOnEveryTerminatorEvenOnTextTheReaderWouldHaveRefused()
    {
        foreach (
            var terminator in new[] { "\r", "\r\n", "\u0085", Chars(0x2028), Chars(0x2029), "\n" }
        )
        {
            var lines = OpenTransport.ClientGenerator.Emit.FreeText.Lines(
                "a" + terminator + "b" + terminator + "c"
            );
            Expect.That(
                lines.SequenceEqual(["a", "b", "c"]),
                "terminator U+"
                    + ((int)terminator[0]).ToString(
                        "X4",
                        System.Globalization.CultureInfo.InvariantCulture
                    )
            );
        }
    }

    [Test]
    public void XmlSpecialCharactersAreEscapedIncludingTheEndOfACdataSection()
    {
        var files = Workspace.Generate(Encoding.UTF8.GetBytes(Catalog(kind => "a <b> & ]]> c")));
        var text = string.Concat(files.Select(f => f.Text));
        Expect.That(
            !text.Contains("]]>", StringComparison.Ordinal)
                && text.Contains("a &lt;b&gt; &amp; ]]&gt; c", StringComparison.Ordinal),
            "escaped"
        );
        Expect.That(S2Compiler.Problems(files).Count == 0, "the documentation is well formed");
    }

    public static IEnumerable<string> Refused() =>
        [
            "\r",
            "\r\n",
            "\u0085",
            Chars(0x2028),
            Chars(0x2029),
            "\u0001",
            "\u001b",
            "\u007f",
            "\u0080",
            "\u009f",
            Chars(0x00AD),
            Chars(0x200B),
            Chars(0x200E),
            Chars(0x202A),
            Chars(0x202E),
            Chars(0x2060),
            Chars(0x2066),
            Chars(0x2069),
            Chars(0xFEFF),
            Chars(0xE0001),
            Chars(0xE000),
            Chars(0xF8FF),
            Chars(0xF0000),
            Chars(0xFDD0),
            Chars(0xFFFE),
            Chars(0xFFFF),
            Chars(0x1FFFE),
            Chars(0x10FFFF),
        ];

    [Test]
    [MethodDataSource(nameof(Refused))]
    public void ACharacterOfOtCat011IsRefusedAtThePointerOfEveryFreeText(string character)
    {
        foreach (var (kind, path, _) in _fields)
        {
            var findings = Workspace.Findings(
                Catalog(k => k == kind ? "x" + character + "y" : Plain(k))
            );
            Expect.That(
                findings.SequenceEqual([("invalid-text", path)]),
                $"U+{char.ConvertToUtf32(character, 0):X4} in the {kind} text: "
                    + string.Join("; ", findings)
            );
        }
    }

    [Test]
    public void ALineFeedIsRefusedInTheFieldsOfOneLineAndAllowedInTheOthers()
    {
        foreach (var (kind, path, singleLine) in _fields)
        {
            var findings = Workspace.Findings(Catalog(k => k == kind ? "x\ny" : Plain(k)));
            Expect.That(
                singleLine ? findings.SequenceEqual([("invalid-text", path)]) : findings.Count == 0,
                $"a line feed in the {kind} text: " + string.Join("; ", findings)
            );
        }
    }

    [Test]
    public void TheLimitsOfTheLengthAreTheLimitsOfTheFormat()
    {
        foreach (var (kind, path, singleLine) in _fields)
        {
            var max = singleLine ? 256 : 4096;
            Expect.That(
                Workspace.Findings(Catalog(k => k == kind ? new string('a', max) : Plain(k))).Count
                    == 0,
                $"{max} code units in the {kind} text"
            );
            var findings = Workspace.Findings(
                Catalog(k => k == kind ? new string('a', max + 1) : Plain(k))
            );
            Expect.That(
                findings.SequenceEqual([("invalid-text", path)]),
                $"{max + 1} code units in the {kind} text: " + string.Join("; ", findings)
            );
        }

        // A pair counts as two UTF-16 code units, and a pair is not a lone surrogate.
        var pairs = Chars(0x1F600);
        Expect.That(
            Workspace
                .Findings(
                    Catalog(k =>
                        k == "type" ? string.Concat(Enumerable.Repeat(pairs, 2048)) : Plain(k)
                    )
                )
                .Count == 0,
            "2048 pairs are 4096 code units"
        );
        Expect.That(
            Workspace
                .Findings(
                    Catalog(k =>
                        k == "type" ? string.Concat(Enumerable.Repeat(pairs, 2049)) : Plain(k)
                    )
                )
                .Count == 1,
            "2049 pairs are too long"
        );
    }

    [Test]
    public void ALoneSurrogateInAValueIsInvalidTextAtItsPointerAndInANameItIsNotJson()
    {
        var value = Catalog(Plain)
            .Replace("text of type", "bad \\ud800 text", StringComparison.Ordinal);
        Expect.That(
            Workspace.Findings(value).SequenceEqual([("invalid-text", "/types/0/description")]),
            string.Join("; ", Workspace.Findings(value))
        );
        var name = Catalog(Plain)
            .Replace(
                "\"name\": \"a\"",
                "\"na\\ud800me\": 1, \"name\": \"a\"",
                StringComparison.Ordinal
            );
        Expect.That(
            Workspace.Findings(name).SequenceEqual([("schema", "")]),
            string.Join("; ", Workspace.Findings(name))
        );
    }

    [Test]
    public void TheTerminalNeverReceivesACatalogCharacterRaw()
    {
        var folder = Workspace.TempFolder("terminal");
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "c.json"),
                "{ \"format\": \"1.0\", \"info\": { \"title\": \"t\", \"version\": \"1.0\" }, \"types\": [], \"services\": [], \"\\u001b[2Jevil\\u202e\": 1 }"
            );
            File.WriteAllText(
                Path.Combine(folder, "g.json"),
                """{ "catalog": "c.json", "output": "o", "namespace": "A" }"""
            );
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(["generate", "--config", "g.json"], output, error, folder);
            Expect.That(exit == GeneratorCli.REFUSED, "exit " + exit);
            var text = error.ToString();
            Expect.That(text.Contains("evil", StringComparison.Ordinal), text);
            Expect.That(
                !text.Any(c => c == '\u001b' || c == (char)0x202E),
                "a control or bidi character reached the terminal"
            );
            Expect.That(
                text.Contains("\\u001b", StringComparison.Ordinal),
                "rendered as an escape: " + text
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void TheTickDescriptionOfTheSpecRichCatalogIsDocumentationAsText()
    {
        var files = Workspace.Generate(Workspace.SpecCatalog("rich"));
        var tick = files.Single(f => f.Name == "Tick.g.cs").Text;
        Expect.That(
            tick.Contains(
                "Compares a &lt; b &amp;&amp; c &gt; d. The text &lt;/summary&gt; and &lt;include file='x' path='y'/&gt; is text, not markup",
                StringComparison.Ordinal
            ),
            tick
        );
        Expect.That(
            S2Compiler.Problems(files).Count == 0,
            "the documentation of Tick is well formed"
        );
    }
}
