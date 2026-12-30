// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// A <c>uri</c> used as the argument of a closed generic template (<c>Box&lt;Uri&gt;</c>, <c>Page&lt;Uri&gt;</c>,
/// <c>Bag&lt;Uri&gt;</c>, <c>Box&lt;Uri?&gt;</c>) compares and hashes by <c>OriginalString</c> ordinal, never by
/// <c>Uri.Equals</c> (#111, OT-WIRE-420).
/// </summary>
internal sealed class GenericUriEqualityTests
{
    private const string CATALOG = """
        {
          "format": "1.0",
          "info": { "title": "GenericUri", "version": "1.0" },
          "types": [
            {
              "name": "Box",
              "entry": "object",
              "parameters": ["T"],
              "members": [
                { "name": "value", "type": "T", "position": 0 }
              ]
            },
            {
              "name": "Page",
              "entry": "object",
              "parameters": ["T"],
              "members": [
                { "name": "items", "type": "list<T>", "position": 0 }
              ]
            },
            {
              "name": "Bag",
              "entry": "object",
              "parameters": ["T"],
              "members": [
                { "name": "entries", "type": "map<T>", "position": 0 }
              ]
            }
          ],
          "closedUses": [
            "Bag<uri>",
            "Box<int32>",
            "Box<nullable<uri>>",
            "Box<uri>",
            "Page<uri>"
          ],
          "services": []
        }
        """;

    private const string SCENARIO = """
        using System;
        using System.Collections.Generic;

        namespace Acme.GenericUri
        {
            internal static class GenericUriScenario
            {
                internal static IReadOnlyList<string> Run()
                {
                    var failures = new List<string>();
                    var lower = new Uri("http://example.com/a");
                    var upper = new Uri("HTTP://EXAMPLE.COM/a");
                    var same = new Uri("http://example.com/a");

                    var boxLower = new Box<Uri> { Value = lower };
                    var boxUpper = new Box<Uri> { Value = upper };
                    var boxSame = new Box<Uri> { Value = same };
                    if (boxLower.Equals(boxUpper))
                    {
                        failures.Add("Box<Uri> treated differing host case as equal");
                    }

                    if (!boxLower.Equals(boxSame) || boxLower.GetHashCode() != boxSame.GetHashCode())
                    {
                        failures.Add("Box<Uri> did not match identical OriginalString");
                    }

                    var nullA = new Box<Uri?> { Value = null };
                    var nullB = new Box<Uri?> { Value = null };
                    var nonNull = new Box<Uri?> { Value = lower };
                    if (!nullA.Equals(nullB) || nullA.GetHashCode() != nullB.GetHashCode())
                    {
                        failures.Add("Box<Uri?> null values did not match");
                    }

                    if (nullA.Equals(nonNull))
                    {
                        failures.Add("Box<Uri?> null matched non-null");
                    }

                    var pageLower = new Page<Uri> { Items = [lower] };
                    var pageUpper = new Page<Uri> { Items = [upper] };
                    var pageSame = new Page<Uri> { Items = [same] };
                    if (pageLower.Equals(pageUpper))
                    {
                        failures.Add("Page<Uri> treated differing host case as equal");
                    }

                    if (!pageLower.Equals(pageSame) || pageLower.GetHashCode() != pageSame.GetHashCode())
                    {
                        failures.Add("Page<Uri> did not match identical OriginalString");
                    }

                    var bagLower = new Bag<Uri> { Entries = new Dictionary<string, Uri> { ["k"] = lower } };
                    var bagUpper = new Bag<Uri> { Entries = new Dictionary<string, Uri> { ["k"] = upper } };
                    var bagSame = new Bag<Uri> { Entries = new Dictionary<string, Uri> { ["k"] = same } };
                    if (bagLower.Equals(bagUpper))
                    {
                        failures.Add("Bag<Uri> treated differing host case as equal");
                    }

                    if (!bagLower.Equals(bagSame) || bagLower.GetHashCode() != bagSame.GetHashCode())
                    {
                        failures.Add("Bag<Uri> did not match identical OriginalString");
                    }

                    var intA = new Box<int> { Value = 7 };
                    var intB = new Box<int> { Value = 7 };
                    var intC = new Box<int> { Value = 8 };
                    if (!intA.Equals(intB) || intA.GetHashCode() != intB.GetHashCode() || intA.Equals(intC))
                    {
                        failures.Add("Box<int> equality regressed");
                    }

                    return failures;
                }
            }
        }
        """;

    [Test]
    public void ClosedGenericUriMembersAndCollectionsCompareByOriginalString()
    {
        var files = Workspace.Generate(Encoding.UTF8.GetBytes(CATALOG), "Acme.GenericUri");
        var (assembly, problems) = S2Compiler.Load(files, SCENARIO);
        Expect.That(assembly is not null, string.Join("\n", problems.Take(20)));
        var run = assembly!
            .GetType("Acme.GenericUri.GenericUriScenario")!
            .GetMethod("Run", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failures = (IReadOnlyList<string>)run.Invoke(null, null)!;
        Expect.That(failures.Count == 0, string.Join("\n", failures));
    }
}
