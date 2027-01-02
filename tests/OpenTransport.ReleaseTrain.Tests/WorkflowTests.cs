using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// The job <c>pack</c> of <c>.github/workflows/release.yml</c> runs on a Mac, so the packages are consumed on Linux by a
/// job of its own, and nothing is published unless it passes. <c>msquic-pin.yml</c> gives the hash to pin for the
/// runner's toolchain. The macOS leg of <c>ci.yml</c> builds that library and runs every test. The text is read by its
/// indentation: two spaces name a job.
/// </summary>
internal sealed class WorkflowTests
{
    [Test]
    public void ThePackagesAreConsumedOnLinuxBeforeAPublish()
    {
        var jobs = Jobs("release.yml");

        var smoke = jobs.GetValueOrDefault("smoke", "");
        foreach (
            var line in (string[])
                [
                    "    needs: pack\n",
                    "    runs-on: ubuntu-latest\n",
                    "    permissions:\n      contents: read\n    steps:\n",
                    "          name: packages\n",
                    "          sudo apt-get install -y -q libmsquic\n",
                    "        working-directory: OpenTransport.NET\n",
                    "dotnet Scripts/PackAll.cs --smoke-only ../packages \"$VERSION\"",
                ]
        )
        {
            Expect.That(
                smoke.Contains(line, StringComparison.Ordinal),
                $"the job smoke does not have '{line.Trim()}':\n{smoke}"
            );
        }

        // A smoke that may fail would not hold the publish back.
        Expect.That(
            !smoke.Contains("continue-on-error", StringComparison.Ordinal),
            $"the job smoke has continue-on-error:\n{smoke}"
        );
        Expect.That(
            jobs["publish"].Contains("    needs: [pack, smoke]\n", StringComparison.Ordinal),
            "the job publish does not need smoke"
        );
        // Exactly this condition: a status function in it, always() for one, would publish after a failed smoke.
        Expect.That(
            jobs["publish"]
                .Contains(
                    "    if: ${{ needs.pack.outputs.mode == 'publish' }}\n",
                    StringComparison.Ordinal
                ),
            "the job publish does not have its exact condition"
        );
    }

    [Test]
    public void ThePinJobIsManualReadOnlyAndComparesTwoBuilds()
    {
        var workflow = Workflow("msquic-pin.yml");
        Expect.That(
            workflow.Contains(
                "\non:\n  workflow_dispatch:\npermissions: {}\n",
                StringComparison.Ordinal
            ),
            "the pin job has a trigger other than a manual dispatch, or a permission at the top"
        );
        Expect.That(
            !workflow.Contains("secrets.", StringComparison.Ordinal)
                && !workflow.Contains("continue-on-error", StringComparison.Ordinal),
            "the pin job reads a secret or goes on after a failure"
        );

        var job = Jobs("msquic-pin.yml").GetValueOrDefault("reproduce", "");
        foreach (
            var line in (string[])
                [
                    "    runs-on: macos-26\n",
                    "    permissions:\n      contents: read\n    steps:\n",
                    "< OpenTransport.NET/build/quic-pin.txt)",
                    "        working-directory: first\n        run: dotnet Scripts/BuildMsQuic.cs\n",
                    "        working-directory: second\n        run: dotnet Scripts/BuildMsQuic.cs\n",
                    "if ! cmp \"$first/libmsquic.dylib\" \"$second/libmsquic.dylib\"; then\n",
                    "            echo \"::error::the two builds differ: there is no hash to pin for this toolchain\"\n            exit 1\n",
                    "jq '{toolchain, sha256, size}'",
                ]
        )
        {
            Expect.That(
                job.Contains(line, StringComparison.Ordinal),
                $"the job reproduce does not have '{line.Trim()}':\n{job}"
            );
        }

        var uses = workflow
            .Split('\n')
            .Where(line => line.Contains("uses: ", StringComparison.Ordinal))
            .ToList();
        Expect.That(
            uses.All(line => Regex.IsMatch(line, "uses: [^@ ]+@[0-9a-f]{40}( |$)")),
            "an action is not pinned by commit"
        );
        Expect.That(
            uses.Count(line => line.Contains("actions/checkout@", StringComparison.Ordinal))
                == workflow.Split("persist-credentials: false\n").Length - 1,
            "a checkout keeps its credentials"
        );
    }

    [Test]
    public void ThePackAndThePinRunOnTheSameMacImage()
    {
        var pack = Jobs("release.yml").GetValueOrDefault("pack", "");
        var pin = Jobs("msquic-pin.yml").GetValueOrDefault("reproduce", "");
        Expect.That(
            RunsOn(pin) == "    runs-on: macos-26",
            $"the job reproduce runs on '{RunsOn(pin)}'"
        );
        Expect.That(
            RunsOn(pack) == RunsOn(pin),
            $"the job pack runs on '{RunsOn(pack)}', not on the image of the job reproduce"
        );
    }

    [Test]
    public void TheMacOsLegOfCiBuildsMsQuicAndRunsEveryTest()
    {
        var job = Jobs("ci.yml").GetValueOrDefault("build-test", "");
        const string BUILD_MSQUIC =
            "      - name: Build native msquic (macOS)\n"
            + "        if: ${{ matrix.os == 'macos-latest' }}\n"
            + "        working-directory: OpenTransport.Quic\n"
            + "        run: dotnet Scripts/BuildMsQuic.cs\n";
        // Without this leg in the matrix nothing runs on a Mac, and the step below is skipped.
        Expect.That(
            job.Contains(
                "        os: [ubuntu-latest, windows-latest, macos-latest]\n",
                StringComparison.Ordinal
            ),
            $"the job build-test has no macos-latest leg:\n{job}"
        );
        var msQuic = job.IndexOf(BUILD_MSQUIC, StringComparison.Ordinal);
        var build = job.IndexOf("      - name: Build\n", StringComparison.Ordinal);
        Expect.That(
            msQuic >= 0 && msQuic < build,
            $"the job build-test does not build msquic on macOS before the build:\n{job}"
        );

        // One test step for every leg: its condition names no system. The one project a leg leaves out is the one
        // that needs a Linux container, named by the variable below on the hosted legs that cannot start one.
        Expect.That(
            job.Contains(
                "      - name: Test\n"
                    + "        if: ${{ hashFiles('OpenTransport.NET/*.slnx', 'OpenTransport.NET/*.sln') != '' }}\n"
                    + "        env:\n"
                    + "          OT_HOSTED_WITHOUT_LINUX_CONTAINERS: ${{ matrix.os != 'ubuntu-latest' }}\n"
                    + "        run: dotnet test --configuration Release --no-build --max-parallel-test-modules 1\n",
                StringComparison.Ordinal
            ),
            $"the job build-test does not run every test on every leg:\n{job}"
        );
        Expect.That(
            job.Split("dotnet test").Length == 2
                && !job.Contains("continue-on-error", StringComparison.Ordinal),
            "the job build-test has another test command, or goes on after a failure"
        );

        var leftOut = Directory
            .EnumerateFiles(
                Path.Combine(RepositoryRoot(), "tests"),
                "*.csproj",
                SearchOption.AllDirectories
            )
            .Where(path =>
                File.ReadAllText(path)
                    .Contains("OT_HOSTED_WITHOUT_LINUX_CONTAINERS", StringComparison.Ordinal)
            )
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();
        Expect.That(
            leftOut is ["OpenTransport.Session.StackExchangeRedis.Tests"],
            "only the project that needs a Linux container may be left out of a leg: "
                + string.Join(", ", leftOut)
        );
    }

    private static string RunsOn(string job) =>
        job.Split('\n')
            .FirstOrDefault(line => line.StartsWith("    runs-on: ", StringComparison.Ordinal))
        ?? "";

    private static string RepositoryRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "OpenTransport.NET.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        return root;
    }

    private static string Workflow(string file) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", file))
            .ReplaceLineEndings("\n");

    private static Dictionary<string, string> Jobs(string file)
    {
        var jobs = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        StringBuilder? job = null;
        var inJobs = false;
        foreach (var line in Workflow(file).TrimEnd('\n').Split('\n'))
        {
            if (line == "jobs:")
            {
                inJobs = true;
            }
            else if (
                inJobs
                && line.Length > 2
                && line.StartsWith("  ", StringComparison.Ordinal)
                && line[2] is not (' ' or '#')
            )
            {
                jobs[line.Trim().TrimEnd(':')] = job = new StringBuilder();
            }
            else
            {
                _ = job?.Append(line).Append('\n');
            }
        }

        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, content) in jobs)
        {
            text[name] = content.ToString();
        }

        return text;
    }
}
