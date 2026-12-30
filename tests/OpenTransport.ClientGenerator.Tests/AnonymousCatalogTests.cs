// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenTransport.ClientGenerator.Catalog;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The marker <c>security.anonymous</c> of an operation (OT-CAT-120, OT-CAT-121): the spec fixture
/// <c>conformance/catalog/anonymous.catalog.json</c> is accepted by the reference check and by this reader, the generator
/// writes <c>anonymous: true</c> into the descriptor of exactly the marked operations, and the output compiles. The
/// 18 refusal cases are run by <c>RefusalTests</c> with the other cases of <c>refusals.json</c>.
/// </summary>
internal sealed class AnonymousCatalogTests
{
    private const string NAMESPACE = "Acme.Public";

    private static byte[] Fixture() => Workspace.SpecCatalog("anonymous");

    private static byte[] HubFixture() => Workspace.SpecCatalog("anonymous-hub");

    [Test]
    public void TheFixtureIsAcceptedByCatalogCheckAndTheReaderAndTheGenerator()
    {
        var (exit, output) = CatalogCheckTool.Check(Encoding.UTF8.GetString(Fixture()));
        Expect.That(exit == 0, output);
        var read = CatalogReader.Read(Fixture());
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
        var findings = ServiceEmitter.Findings(read.Model!);
        Expect.That(
            findings.Count == 0,
            string.Join("; ", findings.Select(f => f.Code + " " + f.Path + " " + f.Message))
        );
    }

    [Test]
    public void TheAnonymousHubFixtureIsAcceptedAndItsInheritedOperationsAreAnonymous()
    {
        var (exit, output) = CatalogCheckTool.Check(Encoding.UTF8.GetString(HubFixture()));
        Expect.That(exit == 0, output);
        var read = CatalogReader.Read(HubFixture());
        Expect.That(
            read.Model is not null && read.Findings.Count == 0,
            string.Join("; ", read.Findings.Select(f => f.Code + " " + f.Path))
        );
        var files = Workspace.GenerateServices(HubFixture(), NAMESPACE);
        var front = files.Single(f => f.Name == "FrontCatalog.g.cs").Text;
        Expect.That(
            front.Contains("Op_Lobby_Chat", StringComparison.Ordinal)
                && front.Contains(", [], null", StringComparison.Ordinal),
            "Chat must inherit null hub roles: " + front
        );
        Expect.That(
            front.Contains("[\"Admin\"]", StringComparison.Ordinal),
            "Report keeps its own roles"
        );
    }

    [Test]
    public void TheDescriptorsOfExactlyTheMarkedOperationsAreAnonymous()
    {
        var files = Workspace.GenerateServices(Fixture(), NAMESPACE);
        var members = AnonymousConstants(files, "MembersCatalog.g.cs");
        Expect.That(
            members.SequenceEqual(["Op_Health", "Op_Welcome_Hello"]),
            "members: " + string.Join(", ", members)
        );
        // Ping lists only rest, so it has no descriptor; Notify is a push and Status inherits deny-all [].
        var pub = AnonymousConstants(files, "PublicCatalog.g.cs");
        Expect.That(
            pub.SequenceEqual([
                "Op_Lobby_Chat",
                "Op_Lobby_Upload",
                "Op_Lobby_Watch",
                "Op_Register",
            ]),
            "public: " + string.Join(", ", pub)
        );
        var membersText = files.Single(f => f.Name == "MembersCatalog.g.cs").Text;
        Expect.That(
            membersText.Contains("[Op_Account_Settings]", StringComparison.Ordinal)
                && membersText.Contains("[\"Admin\", \"User\"]", StringComparison.Ordinal),
            "settings roles"
        );
        Expect.That(
            membersText.Contains(
                "[Op_Welcome_Whoami] = new(Op_Welcome_Whoami, global::OpenTransport.Session.CallShape.Unary, [], []",
                StringComparison.Ordinal
            ),
            "whoami empty roles"
        );
    }

    [Test]
    public void OperationRolesUnderARoleBearingServiceAreThreeState()
    {
        var membersText = Workspace
            .GenerateServices(Fixture(), NAMESPACE)
            .Single(f => f.Name == "MembersCatalog.g.cs")
            .Text;
        Expect.That(
            membersText.Contains(
                "[Op_Health] = new(Op_Health, global::OpenTransport.Session.CallShape.Unary, [], null",
                StringComparison.Ordinal
            ),
            "Health is anonymous (roles null) under a role-bearing service"
        );
        Expect.That(
            membersText.Contains(
                "[Op_Welcome_Whoami] = new(Op_Welcome_Whoami, global::OpenTransport.Session.CallShape.Unary, [], []",
                StringComparison.Ordinal
            ),
            "Whoami inherits deny-all [] from the hub"
        );
        Expect.That(
            membersText.Contains(
                "[Op_Account_Profile] = new(Op_Account_Profile, global::OpenTransport.Session.CallShape.Unary, [], [\"User\"]",
                StringComparison.Ordinal
            ),
            "Profile inherits the service's User role"
        );
    }

    [Test]
    public void TheOutputCompiles()
    {
        var problems = S2Compiler.Problems(Workspace.GenerateServices(Fixture(), NAMESPACE));
        Expect.That(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    /// <summary>The constants of the descriptor lines whose effective roles literal is <c>null</c>, in order.</summary>
    private static List<string> AnonymousConstants(IReadOnlyList<GeneratedFile> files, string name)
    {
        var text = files.Single(f => f.Name == name).Text;
        return
        [
            .. text.Split('\n')
                .Select(line => line.Trim())
                .Where(line =>
                    line.StartsWith("[Op_", StringComparison.Ordinal)
                    && line.Contains("], null", StringComparison.Ordinal)
                )
                .Select(line => line[1..line.IndexOf(']', StringComparison.Ordinal)])
                .Order(StringComparer.Ordinal),
        ];
    }
}
