// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using OpenTransport.Serialization.Generator.Tests;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.CatalogWriter.E2E;

/// <summary>The catalog this project was built from is the one the writer wrote, and it is the spec's catalog of the same fixture.</summary>
internal sealed class CatalogLoopTests
{
    [Test]
    public void TheCatalogThatTheBuildReadIsTheSpecCatalogOfTheFixture()
    {
        var written = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "loop.catalog.json"));
        var expected = File.ReadAllText(
            Path.Combine(SpecLocator.Find(), "conformance", "catalog", "objects.catalog.json")
        );
        var difference = CatalogCompare.Difference(
            CatalogCompare.Canonical(
                CatalogCompare.InNamespace(expected, "OpenTransport.Serialization.Tests.Contracts"),
                withoutText: true,
                withoutServices: false
            ),
            CatalogCompare.Canonical(written, withoutText: true, withoutServices: false)
        );
        Expect.That(difference is null, difference ?? string.Empty);
        Expect.That(
            written.StartsWith("{\n  \"format\": \"1.1\"", StringComparison.Ordinal),
            "the file is not the writer's text"
        );
    }
}
