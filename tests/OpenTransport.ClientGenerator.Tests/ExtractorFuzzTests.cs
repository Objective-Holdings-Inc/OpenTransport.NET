// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using OpenTransport.ClientGenerator.Emit;
using OpenTransport.Serialization.Generator.Tests;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ClientGenerator.Tests;

/// <summary>
/// The metadata of a file that <c>extract-catalog</c> reads is hostile input. Deterministic mutations of the headers of a real
/// assembly (a stream that claims more bytes than an int holds, a root cut short, bytes flipped by a fixed generator) never end
/// in an exception of the tool: the file is a catalog, no catalog, or not an assembly (<c>OTG0011</c>).
/// </summary>
internal sealed class ExtractorFuzzTests
{
    /// <summary>The kitchen sink as an assembly on disk, under a fixed name, so the layout is the same on every run.</summary>
    private static byte[] RealAssembly(out int metadataStart)
    {
        var (_, _, output) = S2Compiler.Catalog(
            [("sink.cs", CatalogSamples.KITCHEN_SINK)],
            "Sink",
            "2.1",
            "FuzzBase"
        );
        using var stream = new MemoryStream();
        Expect.That(output.Emit(stream).Success, "the sink does not emit");
        var bytes = stream.ToArray();
        using var reader = new PEReader(new MemoryStream(bytes));
        metadataStart = reader.PEHeaders.MetadataStartOffset;
        return bytes;
    }

    /// <summary>The file offsets of the (offset, size) fields of every stream header of the metadata root.</summary>
    private static List<(int Offset, int Size)> StreamHeaders(byte[] bytes, int root)
    {
        var versionLength = BitConverter.ToInt32(bytes, root + 12);
        var count = BitConverter.ToUInt16(bytes, root + 16 + versionLength + 2);
        var position = root + 16 + versionLength + 4;
        var headers = new List<(int, int)>();
        for (var i = 0; i < count; i++)
        {
            headers.Add((position, position + 4));
            position += 8;
            while (bytes[position] != 0)
            {
                position++;
            }

            position += 1;
            position = (position + 3) & ~3;
        }

        return headers;
    }

    /// <summary>The assembly with three bytes of its metadata root replaced, by a fixed generator: the same bytes on every run.</summary>
    private static byte[] Mutated(byte[] real, int root, int seed)
    {
        var state = 0x2545F491u;
        var copy = (byte[])real.Clone();
        for (var round = 0; round <= seed; round++)
        {
            copy = (byte[])real.Clone();
            for (var flips = 0; flips < 3; flips++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                copy[root + (int)(state % 0x120)] = (byte)(state >> 24);
            }
        }

        return copy;
    }

    private static (int Exit, string Text) Extract(byte[] content)
    {
        var folder = Workspace.TempFolder("fuzz");
        try
        {
            var path = Path.Combine(folder, "bad.dll");
            File.WriteAllBytes(path, content);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = GeneratorCli.Run(
                [
                    "extract-catalog",
                    "--assembly",
                    path,
                    "--output",
                    Path.Combine(folder, "out.json"),
                ],
                output,
                error,
                folder
            );
            return (exit, output.ToString() + error);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void HostileHeadersNeverEndInAnInternalError()
    {
        var real = RealAssembly(out var root);
        var headers = StreamHeaders(real, root);
        var failures = new List<string>();
        // a stream that claims more bytes than an int holds, at every field of every stream header
        foreach (var field in headers.SelectMany(h => new[] { h.Offset, h.Size }))
        {
            foreach (
                var value in new uint[]
                {
                    0xFFFFFFFF,
                    0x7FFFFFFF,
                    0x80000000,
                    0xFFFFFFF0,
                    0x40000000,
                }
            )
            {
                var copy = (byte[])real.Clone();
                BitConverter.GetBytes(value).CopyTo(copy, field);
                var result = Extract(copy);
                if (result.Text.Contains("OTG0005", StringComparison.Ordinal))
                {
                    failures.Add($"field {field - root} = {value:X8}: {result.Text}");
                }
            }
        }

        // bytes flipped by a fixed generator
        var state = 0x2545F491u;
        for (var seed = 0; seed < 600; seed++)
        {
            var copy = (byte[])real.Clone();
            for (var flips = 0; flips < 3; flips++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                copy[root + (int)(state % 0x120)] = (byte)(state >> 24);
            }

            var result = Extract(copy);
            if (result.Text.Contains("OTG0005", StringComparison.Ordinal))
            {
                failures.Add($"seed {seed}: {result.Text}");
            }
        }

        Expect.That(failures.Count == 0, string.Join("\n", failures.Take(10)));
    }

    // these three seeds made the metadata reader throw an OverflowException (a stream header that claims more than an int holds)
    [Test]
    [Arguments(228)]
    [Arguments(355)]
    [Arguments(506)]
    public void AMutationThatOverflowsTheMetadataReaderIsAFindingAboutTheInput(int seed)
    {
        var real = RealAssembly(out var root);
        var result = Extract(Mutated(real, root, seed));
        Expect.That(
            result.Exit == 1
                && result.Text.Contains("error OTG0011: not-an-assembly:", StringComparison.Ordinal)
                && result.Text.Contains("the metadata is damaged", StringComparison.Ordinal),
            result.Text
        );
    }
}
