using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Config;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>The text the generator writes: golden files, determinism, layout, and the guards of OT-WIRE-407 and OT-WIRE-408.</summary>
internal sealed class EmitTests
{
    private static byte[] Catalog(string name) => Workspace.GeneratorCatalog(name);

    [Test]
    public void TheGoldenCatalogGeneratesTheGoldenFiles()
    {
        var files = Workspace.Generate(Workspace.GoldenCatalog("notes"), "Acme.Notes");
        var expected = Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "Golden", "expected"))
            .ToDictionary(p => Path.GetFileName(p)[..^".txt".Length], File.ReadAllText);
        Expect.That(
            files
                .Select(f => f.Name)
                .SequenceEqual(expected.Keys.OrderBy(k => k, StringComparer.Ordinal)),
            "the files are " + string.Join(", ", files.Select(f => f.Name))
        );
        foreach (var file in files)
        {
            Expect.That(
                expected[file.Name] == file.Text,
                $"{file.Name} differs from its golden file"
            );
        }
    }

    [Test]
    [Arguments("notes")]
    [Arguments("objects")]
    [Arguments("rich")]
    public void TheOutputIsDeterministic(string name)
    {
        var first = Workspace.Generate(Catalog(name));
        var second = Workspace.Generate(Catalog(name));
        Expect.That(first.Count == second.Count, "the number of files");
        for (var i = 0; i < first.Count; i++)
        {
            Expect.That(first[i] == second[i], first[i].Name + " differs between two runs");
        }

        Expect.That(
            first
                .Select(f => f.Name)
                .SequenceEqual(first.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal)),
            "the files are in the order of their names"
        );
        Expect.That(
            first.All(f => !f.Text.Contains('\r', StringComparison.Ordinal) && f.Text[^1] == '\n'),
            "line ends are \\n and the text ends with one"
        );
    }

    [Test]
    public void TheOutputDoesNotDependOnTheOrderOfTheMembersOfTheCatalog()
    {
        var text = Workspace.Text(Workspace.GoldenCatalog("notes"));
        var reordered = text.Replace(
            """
                    { "name": "event", "type": "int32", "position": 0 },
                    { "name": "internal", "type": "int32", "position": 1 },
            """,
            """
                    { "name": "internal", "type": "int32", "position": 1 },
                    { "name": "event", "type": "int32", "position": 0 },
            """,
            StringComparison.Ordinal
        );
        Expect.That(reordered != text, "the catalog was reordered");
        var a = Workspace.Generate(Encoding.UTF8.GetBytes(text));
        var b = Workspace.Generate(Encoding.UTF8.GetBytes(reordered));
        Expect.That(a.SequenceEqual(b), "members in another order give other output");
    }

    [Test]
    public void ThePerNamespaceLayoutWritesOneFileWithEveryTypeInOrder()
    {
        var files = Workspace.Generate(
            Workspace.GoldenCatalog("notes"),
            "Acme.Notes",
            Layout.PerNamespace
        );
        Expect.That(
            files.Count == 1 && files[0].Name == "Acme.Notes.g.cs",
            "one file named for the namespace"
        );
        var text = files[0].Text;
        Expect.That(
            text.StartsWith(DtoEmitter.MARKER, StringComparison.Ordinal),
            "the marker line"
        );
        Expect.That(
            Regex.Count(text, "^namespace ", RegexOptions.Multiline) == 1,
            "one namespace line"
        );
        var order = new[]
        {
            "record Circle",
            "record Keywords",
            "enum Level",
            "record Note",
            "record Page",
            "enum Permission",
            "record Shape",
            "record Shelf",
            "record Square",
        };
        var at = order.Select(o => text.IndexOf(o, StringComparison.Ordinal)).ToList();
        Expect.That(
            at.All(i => i > 0) && at.SequenceEqual(at.Order()),
            "types in the order of their names: " + string.Join(",", at)
        );
    }

    [Test]
    public void InternalVisibilityMakesEveryTypeInternal()
    {
        var files = Workspace.Generate(Workspace.GoldenCatalog("notes"), publicTypes: false);
        Expect.That(
            files.All(f => !Regex.IsMatch(f.Text, @"^public ", RegexOptions.Multiline))
                && files.Any(f =>
                    f.Text.Contains("internal sealed partial record", StringComparison.Ordinal)
                ),
            "a public type was written"
        );
    }

    [Test]
    [Arguments("notes")]
    [Arguments("objects")]
    [Arguments("rich")]
    public void ADtoHasNoSetterNoPublicFieldAndNoMutableCollectionMember(string name)
    {
        var files = Workspace.Generate(Catalog(name));
        var problems = new List<string>();
        foreach (
            var line in files.SelectMany(f => f.Text.Split('\n').Select(l => (f.Name, Line: l)))
        )
        {
            var text = line.Line.Trim();
            if (text.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (Regex.IsMatch(text, @"\bset\s*(;|=>)"))
            {
                problems.Add($"{line.Name}: a setter: {text}");
            }

            var isField = Regex.IsMatch(
                text,
                @"^(public|internal|protected|private)\s+(?!.*\b(record|enum|class|struct)\b)[^({=]*;$"
            );
            if (isField && !text.StartsWith("private readonly ", StringComparison.Ordinal))
            {
                problems.Add($"{line.Name}: a field that is not private readonly: {text}");
            }

            // The type of every member the record declares (a property or its backing field); the bodies of the private
            // helpers may use a Dictionary or an array to build a read-only copy.
            var isMember = text.StartsWith("public required ", StringComparison.Ordinal) || isField;
            if (
                isMember
                && Regex.IsMatch(
                    text,
                    @"(?<![A-Za-z])(List|Dictionary|HashSet|SortedSet|ICollection|IList|IDictionary|ISet)<"
                )
            )
            {
                problems.Add($"{line.Name}: a mutable collection type: {text}");
            }

            if (isMember && Regex.IsMatch(text, @"(?<!byte)\[\]"))
            {
                problems.Add($"{line.Name}: an array other than byte[]: {text}");
            }
        }

        Expect.That(problems.Count == 0, string.Join("\n", problems));
    }

    [Test]
    [Arguments("notes")]
    [Arguments("objects")]
    [Arguments("rich")]
    public void EveryUuidSlotIsAGuidAndNeverAString(string name)
    {
        var model = Workspace.Accept(Catalog(name));
        var files = Workspace.Generate(Catalog(name)).ToDictionary(f => f.Name, f => f.Text);
        var checkedMembers = 0;
        var problems = new List<string>();
        var members = model
            .Objects.SelectMany(o => o.Members.Select(m => (Type: o.Name, Member: m)))
            .Concat(model.Unions.SelectMany(u => u.Members.Select(m => (Type: u.Name, Member: m))));
        foreach (var (type, member) in members)
        {
            var uuids = Regex.Count(member.Type, @"\buuid\b");
            if (uuids == 0)
            {
                continue;
            }

            checkedMembers++;
            var property = DtoEmitter.Property(member.Name);
            var line = files[type + ".g.cs"]
                .Split('\n')
                .Single(l =>
                    l.TrimStart().StartsWith("public required ", StringComparison.Ordinal)
                    && (
                        l.Contains(" " + property + " {", StringComparison.Ordinal)
                        || l.TrimEnd().EndsWith(" " + property, StringComparison.Ordinal)
                    )
                );
            var guids = Regex.Count(line, @"global::System\.Guid");
            if (guids != uuids)
            {
                problems.Add(
                    $"{type}.{property}: {uuids} uuid in '{member.Type}', {guids} Guid in '{line.Trim()}'"
                );
            }
        }

        Console.WriteLine($"{name}: {checkedMembers} members with a uuid checked");
        Expect.That(problems.Count == 0, string.Join("\n", problems));
        if (name != "objects")
        {
            Expect.That(checkedMembers > 0, "the fixture has uuid members");
        }
    }

    [Test]
    public void WireNamesThatAreCSharpKeywordsKeepTheirWireNames()
    {
        var keywords = Workspace
            .Generate(Workspace.GoldenCatalog("notes"))
            .Single(f => f.Name == "Keywords.g.cs")
            .Text;
        foreach (var property in new[] { "Event", "Internal", "Object", "Params", "String" })
        {
            Expect.That(
                Regex.IsMatch(
                    keywords,
                    @"public required [^\n]* " + property + @"( \{ get; init; \})?\n"
                ),
                property
            );
        }

        Expect.That(
            !keywords.Contains("DataMember(Name", StringComparison.Ordinal),
            "the wire name is never set"
        );
    }

    [Test]
    public void DescriptionAndObsoleteBecomeDocumentationAndNoPublicDeclarationIsUndocumented()
    {
        var files = Workspace.Generate(Workspace.GoldenCatalog("notes"));
        var note = files.Single(f => f.Name == "Note.g.cs").Text;
        Expect.That(
            note.Contains("&lt;b&gt;a title&lt;/b&gt; &amp; more.", StringComparison.Ordinal),
            "escaped documentation"
        );
        Expect.That(
            note.Contains("/// Obsolete: Use labels.", StringComparison.Ordinal),
            "the obsolete message is a remark"
        );
        Expect.That(
            !note.Contains("Obsolete(", StringComparison.Ordinal),
            "no [Obsolete]: the S2 codecs name every member (S7-Q9)"
        );
        var problems = new List<string>();
        foreach (var file in files)
        {
            var lines = file.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();
                var declares =
                    line.StartsWith("public ", StringComparison.Ordinal)
                    || line.StartsWith("internal ", StringComparison.Ordinal)
                    || Regex.IsMatch(line, "^[A-Z][A-Za-z0-9]* = ");
                if (declares)
                {
                    var before = i - 1;
                    while (before >= 0 && lines[before].TrimStart() is ['[', ..])
                    {
                        before--;
                    }

                    if (
                        before < 0
                        || !lines[before].TrimStart().StartsWith("///", StringComparison.Ordinal)
                    )
                    {
                        problems.Add($"{file.Name}:{i + 1}: {line}");
                    }
                }
            }
        }

        Expect.That(problems.Count == 0, string.Join("\n", problems));
        Expect.That(
            files.All(f => !f.Text.Contains("#pragma", StringComparison.Ordinal)),
            "no pragma in generated code"
        );
    }

    [Test]
    public void ATemplateClosedWithANullableArgumentKeepsTheNull()
    {
        const string catalog = """
            {
              "format": "1.0", "info": { "title": "t", "version": "1.0" },
              "types": [
                { "name": "Pair", "entry": "object", "parameters": ["K", "V"], "members": [
                  { "name": "first", "type": "K", "position": 0 }, { "name": "second", "type": "V", "position": 1 } ] },
                { "name": "Use", "entry": "object", "members": [
                  { "name": "pairs", "type": "list<Pair<string,nullable<int32>>>", "position": 0 } ] }
              ],
              "services": []
            }
            """;
        var use = Workspace
            .Generate(Encoding.UTF8.GetBytes(catalog))
            .Single(f => f.Name == "Use.g.cs")
            .Text;
        Expect.That(
            use.Contains("IReadOnlyList<Pair<string, int?>> Pairs", StringComparison.Ordinal),
            "the closed use keeps the nullable argument"
        );
    }

    [Test]
    public void OnlyATypeWithACollectionMemberCarriesAnEquality()
    {
        var files = Workspace
            .Generate(Workspace.GeneratorCatalog("rich"))
            .ToDictionary(f => f.Name, f => f.Text);
        foreach (
            var name in new[]
            {
                "Containers",
                "Ids",
                "Everything",
                "Page",
                "Moments",
                "Money",
                "Box",
                "Uses",
            }
        )
        {
            Expect.That(
                files[name + ".g.cs"].Contains("GetHashCode", StringComparison.Ordinal),
                name + " has a collection member"
            );
        }

        foreach (
            var name in new[]
            {
                "Tick",
                "Circle",
                "Square",
                "Tree",
                "Stamp",
                "Started",
                "Pair",
                "Note",
            }
        )
        {
            Expect.That(
                !files[name + ".g.cs"].Contains("GetHashCode", StringComparison.Ordinal),
                name + " has no collection member and keeps the equality of the compiler"
            );
        }
    }

    [Test]
    public void EveryOtgIdOfTheGeneratorIsDocumented()
    {
        var documented = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "diagnostics.md.txt")
        );
        foreach (
            var id in new[]
            {
                Config.ConfigReader.CODE,
                "OTG0003",
                "OTG0005",
                OutputFolder.TOO_LARGE_CODE,
                OutputFolder.STALE_CODE,
                OutputFolder.UNSAFE_CODE,
                "services-not-validated",
            }
        )
        {
            Expect.That(
                documented.Contains("### " + id, StringComparison.Ordinal),
                id + " has no entry in docs/diagnostics.md"
            );
        }
    }
}
