// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// The copy rules of <see cref="ProbeSources"/>: what is copied, what a failed copy leaves behind, which repository
/// a copy serves, and what a removal that fails reports (#126). Each test makes its own copy, so none touches the
/// process's copy.
/// </summary>
internal sealed class ProbeSourcesTests
{
    [Test]
    public void TheCopySkipsGitBuildOutputAndLinks()
    {
        var source = NewTree();
        var outside = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            Write(source, "src/Keep.cs", "class Keep;");
            Write(source, "src/nested/Also.cs", "class Also;");
            Write(source, ".git", "gitdir: ../elsewhere"); // a worktree's git file
            Write(source, "sub/.git/HEAD", "ref: refs/heads/main"); // a git folder below the root
            Write(source, "src/bin/Debug/out.dll", "bytes");
            Write(source, "src/obj/project.assets.json", "{}");
            Write(source, "artifacts/old.txt", "old");
            Write(source, ".artifacts/old.txt", "old");
            Write(source, "TestResults/run.trx", "trx");
            Write(outside, "Outside.cs", "class Outside;");
            LinkDirectory(Path.Combine(source, "linked"), outside);
            LinkFile(Path.Combine(source, "src", "Alias.cs"), Path.Combine(outside, "Outside.cs"));

            var copy = guard.Folder(source);
            var copied = Directory
                .EnumerateFiles(copy, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(copy, path).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            Expect.That(
                copied.SequenceEqual(new[] { "src/Keep.cs", "src/nested/Also.cs" }),
                "the copy holds: " + string.Join(", ", copied)
            );
        }
        finally
        {
            guard.Remove();
            Delete(source);
            Delete(outside);
        }
    }

    [Test]
    public void AFailedCopyLeavesNoPartialFolder()
    {
        var source = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            // Root.cs is copied before the folder with the open file, so a partial copy exists when the copy fails.
            Write(source, "Root.cs", "class Root;");
            Write(source, "sub/Locked.cs", "class Locked;");
            using (
                new FileStream(
                    Path.Combine(source, "sub", "Locked.cs"),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None
                )
            )
            {
                Expect.Throws<IOException>(() => guard.Folder(source));
            }

            var copies = Path.Combine(source, "artifacts", "s7-tests");
            var leftovers = Directory.Exists(copies)
                ? Directory.GetDirectories(copies, "probe-*")
                : Array.Empty<string>();
            Expect.That(
                leftovers.Length == 0,
                "a partial copy was left: " + string.Join(", ", leftovers)
            );
            // The failure is kept: the process cannot serve a copy it failed to make, and says so.
            Expect.Throws<InvalidOperationException>(() => guard.Folder(source));
        }
        finally
        {
            guard.Remove();
            Delete(source);
        }
    }

    [Test]
    public void ASecondRepositoryIsRefusedAndTheFirstCopyIsStillServed()
    {
        var first = NewTree();
        var second = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            Write(first, "A.cs", "class A;");
            var copy = guard.Folder(first);
            Expect.That(
                guard.Folder(first) == copy,
                "the same repository must be served the same copy"
            );
            Expect.That(
                guard.Folder(first + Path.DirectorySeparatorChar) == copy,
                "a trailing directory separator must resolve to the same copy"
            );
            Expect.Throws<InvalidOperationException>(() => guard.Folder(second));
            // The refusal must not disturb the first copy: it is still the copy served, and its files are still there.
            Expect.That(
                guard.Folder(first) == copy,
                "after the refused second repository, the first copy must still be served"
            );
            Expect.That(
                File.Exists(Path.Combine(copy, "A.cs")),
                "the first copy lost its files after the refusal"
            );
        }
        finally
        {
            guard.Remove();
            Delete(first);
            Delete(second);
        }
    }

    // Assumes a non-root user on Linux: root may unlink entries in a folder without write permission, and then the
    // removal would not fail, so the test would report a failure that does not occur.
    [Test]
    public void ACopyThatCannotBeRemovedFailsWithItsFolderAndCanBeRemovedLater()
    {
        var source = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            Write(source, "A.cs", "class A;");
            var copy = guard.Folder(source);
            InvalidOperationException? failure;
            if (OperatingSystem.IsWindows())
            {
                // A file that is open cannot be deleted on Windows.
                using (
                    new FileStream(
                        Path.Combine(copy, "A.cs"),
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.None
                    )
                )
                {
                    failure = CaptureRefusal<InvalidOperationException>(guard.Remove);
                }
            }
            else
            {
                // Unlinking an entry needs write permission on its folder: without it the copy cannot be emptied.
                File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    failure = CaptureRefusal<InvalidOperationException>(guard.Remove);
                }
                finally
                {
                    File.SetUnixFileMode(
                        copy,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    );
                }
            }

            Expect.That(
                failure is not null && failure.Message.Contains(copy, StringComparison.Ordinal),
                "the removal failure must name the copy: " + failure?.Message
            );
            guard.Remove();
            Expect.That(!Directory.Exists(copy), "the copy was not removed on the second attempt");
        }
        finally
        {
            guard.Remove();
            Delete(source);
        }
    }

    [Test]
    [NotInParallel("dotnet-build")]
    public void GeneratorDllRefusesASecondRepositoryEvenAfterCaching()
    {
        var first = NewTree();
        var second = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            Write(
                first,
                "src/OpenTransport.ClientGenerator/OpenTransport.ClientGenerator.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
                    + "  <PropertyGroup>\n"
                    + "    <TargetFramework>net11.0</TargetFramework>\n"
                    + "    <OutputType>Library</OutputType>\n"
                    + "  </PropertyGroup>\n"
                    + "</Project>\n"
            );
            var dll = guard.GeneratorDll(first);
            Expect.That(File.Exists(dll), "expected the built generator dll at " + dll);
            Expect.Throws<InvalidOperationException>(() => guard.GeneratorDll(second));
            Expect.That(
                guard.GeneratorDll(first) == dll,
                "after the refused second repository, the first dll must still be served"
            );
        }
        finally
        {
            guard.Remove();
            Delete(first);
            Delete(second);
        }
    }

    [Test]
    public void RemoveDeletesReadOnlyFilesInTheCopy()
    {
        var source = NewTree();
        var guard = new ProbeSources.Guard();
        try
        {
            Write(source, "nested/ReadOnly.cs", "class ReadOnly;");
            var copy = guard.Folder(source);
            var copied = Path.Combine(copy, "nested", "ReadOnly.cs");
            File.SetAttributes(copied, File.GetAttributes(copied) | FileAttributes.ReadOnly);
            guard.Remove();
            Expect.That(!Directory.Exists(copy), "the copy with a read-only file was not removed");
        }
        finally
        {
            guard.Remove();
            Delete(source);
        }
    }

    // Runs the action and returns the refusal of type T that it throws, or null when it throws none.
    private static T? CaptureRefusal<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
            return null;
        }
        catch (T refusal)
        {
            return refusal;
        }
    }

    private static string NewTree()
    {
        var folder = Path.Combine(
            Path.GetTempPath(),
            "probe-rules-" + Guid.NewGuid().ToString("N")
        );
        _ = Directory.CreateDirectory(folder);
        return folder;
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void LinkDirectory(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no privilege, so the test does not depend on developer mode.
            Run("cmd.exe", "/c", "mklink", "/J", link, target);
        }
        else
        {
            File.CreateSymbolicLink(link, target);
        }
    }

    // The file link is part of the rule under test (a link is never copied), so a host that cannot make one fails the
    // test: on Windows that needs developer mode or the symbolic link privilege.
    private static void LinkFile(string link, string target) =>
        File.CreateSymbolicLink(link, target);

    private static void Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, $"{program} {string.Join(' ', arguments)}");
        Expect.That(
            process.ExitCode == 0,
            $"{program} {string.Join(' ', arguments)} exited {process.ExitCode}: {output.Result}{error.Result}"
        );
    }
}
