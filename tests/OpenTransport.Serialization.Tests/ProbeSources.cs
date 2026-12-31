// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using TUnit.Core;

namespace OpenTransport.Serialization.Tests;

/// <summary>
/// One private copy of the repository per test process, in the repository's ignored <c>artifacts</c> folder. The probes
/// that build, pack or run the repository's projects use the copy's projects, and the copy is the only place their
/// build output goes. See the Writes paragraph below for everything else a probe writes.
/// <para>
/// Why: builds, packs and smoke runs write intermediate and output folders next to the projects they build, and a clean
/// deletes them. Two test processes that do that to the repository itself collide: CS2012 when a generator's obj file
/// is in use, MSB3030 when a referenced output was cleaned away, and folders deleted under a running build (#126).
/// </para>
/// <para>
/// What: the first call copies the repository into <c>artifacts/s7-tests/probe-GUID</c> (an ignored folder). Every
/// later call of the same process gets that copy. Probes reference <see cref="Src"/>, import the targets under <see
/// cref="Folder"/>, and run the generator from <see cref="GeneratorDll"/>. Tests of one process share that copy, so
/// they still share its obj folders: keep the <c>[NotInParallel("dotnet-build")]</c> keys. Each test process has its
/// own copy. The copy is removed when the test session ends; if that fails, the session fails and names the folder.
/// </para>
/// <para>
/// Not copied, at any depth: <c>.git</c> (a folder in a clone, a file in a worktree), <c>bin</c>, <c>obj</c>,
/// <c>artifacts</c>, <c>.artifacts</c>, <c>TestResults</c>, and every link. A symbolic link or junction is neither
/// followed nor copied, so the copy cannot loop.
/// </para>
/// <para>
/// Writes: a probe's build and run write their <c>bin</c>, <c>obj</c> and <c>artifacts</c> folders inside the copy. A
/// restore writes the NuGet global packages folder, which the machine shares and which is not part of the repository.
/// The smoke test (<c>ReleaseTrain.Tests</c>) packs into a folder of its own in the system temporary folder, with its
/// intermediate output there too. Its smoke run (<c>Scripts/PackAll.cs --smoke-only</c>) sets <c>DOTNET_CLI_HOME</c> to
/// a folder in the system temporary folder and writes its consumer under the copy's <c>.artifacts/consumer</c>. The
/// folders of <c>Workspace.TempFolder</c> (where the generator writes its output) are made under the repository's
/// ignored <c>artifacts/s7-tests</c>, not in the copy. Probes do not write the repository's own <c>bin</c> or
/// <c>obj</c> folders.
/// </para>
/// </summary>
internal static class ProbeSources
{
    private static readonly Guard ProcessGuard = new();

    // Folders that are build output, test output or git's own data.
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "artifacts",
        ".artifacts",
        "TestResults",
    };

    private const string GIT_FILE = ".git";

    /// <summary>This process's copy of the repository at <paramref name="root"/>, made on the first call.</summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="root"/> is not the repository this process copied, or the copy could not be made.
    /// </exception>
    internal static string Folder(string root) => ProcessGuard.Folder(root);

    /// <summary>The <c>src</c> folder of this process's copy: the projects a probe references.</summary>
    internal static string Src(string root) => Path.Combine(Folder(root), "src");

    /// <summary>
    /// The generator (<c>OpenTransport.ClientGenerator.dll</c>) built in this process's copy, in the configuration of
    /// the running test. It is built once per process. A probe runs this tool, so it never reads the repository's own
    /// output.
    /// </summary>
    internal static string GeneratorDll(string root) => ProcessGuard.GeneratorDll(root);

    /// <summary>
    /// Removes this process's copy when the test session ends. A copy that cannot be removed (a file in it is still in
    /// use) fails the session with its path, so the folder is never left behind without a report.
    /// </summary>
    [After(HookType.TestSession)]
    public static void RemoveCopy() => ProcessGuard.Remove();

    /// <summary>
    /// A copy of one repository: the first call makes it, every later call with the same root is served it, and
    /// <see cref="Remove"/> deletes it. A test process has one (<see cref="ProbeSources"/>); a test may make its own to
    /// check these rules without touching the process's copy.
    /// </summary>
    internal sealed class Guard
    {
        private readonly object _gate = new();
        private string? _root; // the repository the copy was made from
        private string? _copy; // the copy, once made
        private string? _generatorDll; // the generator built in that copy
        private Exception? _failure; // a copy that could not be made: every later call fails with it

        internal string Folder(string root)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            lock (_gate)
            {
                if (_failure is not null)
                {
                    throw new InvalidOperationException(
                        "This process could not copy the repository: " + _failure.Message,
                        _failure
                    );
                }

                if (_copy is null)
                {
                    try
                    {
                        _copy = Copy(full);
                    }
                    catch (Exception failure)
                    {
                        _failure = failure;
                        throw;
                    }

                    _root = full;
                    return _copy;
                }

                if (!string.Equals(_root, full, Comparison()))
                {
                    throw new InvalidOperationException(
                        $"This process copied the repository at {_root} and cannot serve {full}: "
                            + "a test process has one copy."
                    );
                }

                return _copy;
            }
        }

        internal string GeneratorDll(string root)
        {
            lock (_gate)
            {
                var folder = Folder(root);
                if (_generatorDll is not null)
                {
                    return _generatorDll;
                }

                var project = Path.Combine(
                    folder,
                    "src",
                    "OpenTransport.ClientGenerator",
                    "OpenTransport.ClientGenerator.csproj"
                );
                // The framework is the project's own TargetFramework, as MSBuild evaluates it; the configuration is the
                // one this test run was built in.
                var framework = ProjectProperty(project, "TargetFramework");
                var configuration = new DirectoryInfo(
                    AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
                )
                    .Parent!
                    .Name;
                Build(project, configuration);
                var dll = Path.Combine(
                    Path.GetDirectoryName(project)!,
                    "bin",
                    configuration,
                    framework,
                    "OpenTransport.ClientGenerator.dll"
                );
                if (!File.Exists(dll))
                {
                    throw new InvalidOperationException("the generator was not built: " + dll);
                }

                _generatorDll = dll;
                return dll;
            }
        }

        /// <summary>
        /// Deletes the copy. A copy that cannot be deleted stays set for a retry, and the error names it.
        /// </summary>
        internal void Remove()
        {
            lock (_gate)
            {
                if (_copy is not null && Directory.Exists(_copy))
                {
                    try
                    {
                        DeleteTree(_copy);
                    }
                    catch (Exception failure)
                        when (failure is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException(
                            "The test copy of the repository was not removed and is left in place: "
                                + $"{_copy}. {failure.Message}",
                            failure
                        );
                    }
                }

                _copy = null;
                _root = null;
                _generatorDll = null;
            }
        }

        private static string Copy(string root)
        {
            var copy = Path.Combine(
                root,
                "artifacts",
                "s7-tests",
                "probe-" + Guid.NewGuid().ToString("N")
            );
            _ = Directory.CreateDirectory(copy);
            try
            {
                CopyTree(root, copy);
                return copy;
            }
            catch (Exception failure)
            {
                // A partial copy is never left behind: it is deleted here. If that fails too, both errors are reported.
                try
                {
                    DeleteTree(copy);
                }
                catch (Exception cleanup)
                    when (cleanup is IOException or UnauthorizedAccessException)
                {
                    throw new AggregateException(
                        $"The copy failed ({failure.Message}) and its partial folder {copy} "
                            + $"was not removed ({cleanup.Message}).",
                        failure,
                        cleanup
                    );
                }

                throw;
            }
        }
    }

    private static void CopyTree(string source, string target)
    {
        var folder = new DirectoryInfo(source);
        foreach (var file in folder.EnumerateFiles())
        {
            if (Skipped(file))
            {
                continue;
            }

            _ = file.CopyTo(Path.Combine(target, file.Name));
        }

        foreach (var directory in folder.EnumerateDirectories())
        {
            if (Skipped(directory))
            {
                continue;
            }

            var next = Path.Combine(target, directory.Name);
            _ = Directory.CreateDirectory(next);
            CopyTree(directory.FullName, next);
        }
    }

    // A link is never followed (a directory link back into the repository would make the copy loop) and never copied.
    // Only real links are skipped: other reparse points, such as a cloud placeholder, are files that the copy needs.
    // git's file (a worktree's .git) and git's folder are both skipped, whatever their case.
    private static bool Skipped(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null)
        {
            return true;
        }

        return entry is FileInfo
            ? string.Equals(entry.Name, GIT_FILE, StringComparison.OrdinalIgnoreCase)
            : SkippedFolders.Contains(entry.Name);
    }

    private static void DeleteTree(string folder)
    {
        ClearReadOnly(folder);
        Directory.Delete(folder, recursive: true);
    }

    private static void ClearReadOnly(string folder)
    {
        var directory = new DirectoryInfo(folder);
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (
                entry.LinkTarget is not null
                || (entry.Attributes & FileAttributes.ReparsePoint) != 0
            )
            {
                continue;
            }

            if (entry is DirectoryInfo child)
            {
                ClearReadOnly(child.FullName);
            }
            else if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
            {
                entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
    }

    // A project's property as MSBuild evaluates it (Directory.Build.props included), so the generator's framework is
    // read, not assumed. A property with more than one value (multi-targeting) is refused.
    private static string ProjectProperty(string project, string name)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "msbuild", project, "-getProperty:" + name, "-nologo" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, "reading " + name + " of " + project);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "reading " + name + " of " + project + " failed:\n" + error.Result
            );
        }

        var value = output.Result.Trim();
        if (value.Length == 0 || value.Contains(';', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{project} must have one {name}, found \"{value}\""
            );
        }

        return value;
    }

    // The generator's own build, in the copy. It starts through ProbeProcess.Start, so no build node or build server
    // outlives it, and it is bounded by ProbeProcess.Finish.
    private static void Build(string project, string configuration)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (
            var argument in new[] { "build", project, "-c", configuration, "-v", "q", "--nologo" }
        )
        {
            start.ArgumentList.Add(argument);
        }

        using var process = ProbeProcess.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        ProbeProcess.Finish(process, output, error, "building " + project);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "building " + project + " failed:\n" + output.Result + error.Result
            );
        }
    }

    private static StringComparison Comparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
