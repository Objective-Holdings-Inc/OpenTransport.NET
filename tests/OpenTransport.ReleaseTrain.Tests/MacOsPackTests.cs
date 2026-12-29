using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.ReleaseTrain.Tests;

/// <summary>
/// <c>pack</c> puts the macOS msquic library into <c>OpenTransport.Quic.Native</c>: it has OpenTransport.Quic's script
/// build it, refuses a library that has no pinned hash for the toolchain that built it, requires it of the pack and
/// compares what is in the package with the hash that passed the pin check. The fixture's scripts and
/// project stand in for the ones of OpenTransport.Quic; the real script builds on a Mac arm64 only.
/// </summary>
[NotInParallel("dotnet-build")]
internal sealed class MacOsPackTests
{
    private const string VERSION = "0.1.0-beta.1";
    private const string ID = "OpenTransport.Quic.Native";
    private const string ENTRY = "runtimes/osx-arm64/native/libmsquic.dylib";
    private const string BUILT = "the library the build script made";

    private const string BUILD =
        "using System.IO;\n"
        + "Directory.CreateDirectory(\"artifacts/native/osx-arm64\");\n"
        + "File.WriteAllText(\"artifacts/native/osx-arm64/libmsquic.dylib\", \""
        + BUILT
        + "\");\n"
        + "File.WriteAllText(\"artifacts/native/osx-arm64/other.dylib\", \"another file\");\n"
        + "File.WriteAllText(\"artifacts/native/osx-arm64/libmsquic.build.json\", "
        + "\"{\\\"toolchain\\\":{\\\"clang\\\":\\\"a compiler\\\",\\\"sdk\\\":\\\"a kit\\\"}}\");\n";

    private const string TOOLCHAIN = """{"clang":"a compiler","sdk":"a kit"}""";

    // A target of the package's project that replaces the build record while the pack runs, after the pin check.
    private const string REPLACE_RECORD =
        "              <Target Name=\"ReplaceTheRecord\" BeforeTargets=\"GenerateNuspec\">\n"
        + "                <WriteLinesToFile File=\"../../artifacts/native/osx-arm64/libmsquic.build.json\" Lines=\"{&quot;toolchain&quot;:{&quot;clang&quot;:&quot;a later compiler&quot;,&quot;sdk&quot;:&quot;a kit&quot;}}\" Overwrite=\"true\" />\n"
        + "              </Target>\n";

    // A target of the package's project that replaces the staged library while the pack runs, after the pin check.
    private const string REPLACE =
        "              <Target Name=\"ReplaceTheLibrary\" BeforeTargets=\"GenerateNuspec\">\n"
        + "                <WriteLinesToFile File=\"../../artifacts/native/osx-arm64/libmsquic.dylib\" Lines=\"a library nobody checked\" Overwrite=\"true\" />\n"
        + "              </Target>\n";

    private static readonly string BuiltHash = Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(BUILT))
    );

    private static string Pin(string toolchain, string hash) =>
        $$"""{"toolchain":{{toolchain}},"sha256":"{{hash}}"}""";

    private static Train Arrange(
        string packed = "libmsquic.dylib",
        string build = BUILD,
        string? pins = null,
        string replace = ""
    )
    {
        var train = new Train();
        var item =
            packed.Length == 0
                ? ""
                : $"""<None Include="../../artifacts/native/osx-arm64/{packed}" Pack="true" PackagePath="{ENTRY}" />""";
        train.Write(
            Train.QUIC,
            $"src/{ID}/{ID}.csproj",
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <IncludeBuildOutput>false</IncludeBuildOutput>
                <SuppressDependenciesWhenPacking>true</SuppressDependenciesWhenPacking>
                <Description>fixture</Description>
                <Authors>fixture</Authors>
              </PropertyGroup>
              <ItemGroup>
                <None Include="../../README.md" Pack="true" PackagePath="" />
                {item}
              </ItemGroup>
              <Target Name="RequireTheMacOsAsset" BeforeTargets="GenerateNuspec">
                <Error Condition="'$(RequireMacOsAsset)' != 'true'" Text="the pack did not require the macOS asset" />
              </Target>
            {replace}
            </Project>
            """
        );
        train.Write(Train.QUIC, "Scripts/FetchNative.cs", "return 0;\n");
        train.Write(Train.QUIC, "Scripts/BuildMsQuic.cs", build);
        train.Write(
            Train.QUIC,
            "eng/msquic.json",
            "{\"macos\":{\"reproducible\":[" + (pins ?? Pin(TOOLCHAIN, BuiltHash)) + "]}}"
        );
        train.Write(Train.QUIC, ".gitignore", "bin/\nobj/\nartifacts/\n");
        train.Commit(Train.QUIC, "native package");
        Train.Git(train.Repo(Train.QUIC), "push", "-q", "origin", "main");
        train.Release(packages: $"{ID} {Train.QUIC} src/{ID}/{ID}.csproj none\n");
        return train;
    }

    private static (int Exit, string Output) Pack(Train train, string output) =>
        Train.Run(
            "pack",
            "--version",
            VERSION,
            "--net",
            train.Net,
            "--spec",
            train.Repo(Train.SPEC),
            "--quic",
            train.Repo(Train.QUIC),
            "--serializers",
            train.Repo(Train.SERIALIZERS),
            "--endpoints",
            train.Repo(Train.ENDPOINTS),
            "--output",
            output,
            "--no-smoke"
        );

    [Test]
    public void ThePackBuildsTheMacOsLibraryAndPacksIt()
    {
        using var train = Arrange();
        var output = Path.Combine(train.Root, "out");

        var (exit, log) = Pack(train, output);

        Expect.That(exit == 0, log);
        using var zip = ZipFile.OpenRead(Path.Combine(output, $"{ID}.{VERSION}.nupkg"));
        using var reader = new StreamReader(zip.Entries.Single(e => e.FullName == ENTRY).Open());
        Expect.That(reader.ReadToEnd() == BUILT, "the packed library is the built one");
        var manifest = File.ReadAllText(Path.Combine(output, "release-manifest.md"));
        Expect.That(
            manifest.Contains(
                "libmsquic.dylib` was built with: clang: a compiler; sdk: a kit\n",
                StringComparison.Ordinal
            ),
            manifest
        );
    }

    [Test]
    [Arguments("")]
    [Arguments("another hash")]
    [Arguments("another toolchain")]
    public void ALibraryWithoutAPinnedHashForItsToolchainIsNotPacked(string pinned)
    {
        var pins = pinned switch
        {
            "another hash" => Pin(TOOLCHAIN, new string('0', 64)),
            "another toolchain" => Pin("""{"clang":"a newer compiler","sdk":"a kit"}""", BuiltHash),
            _ => "",
        };
        using var train = Arrange(pins: pins);
        var output = Path.Combine(train.Root, "out");

        var (exit, log) = Pack(train, output);

        Expect.That(exit == 1, log);
        Expect.That(
            log.Contains("no hash pinned in eng/msquic.json", StringComparison.Ordinal),
            log
        );
        Expect.That(log.Contains(BuiltHash, StringComparison.Ordinal), log);
        Expect.That(!Directory.EnumerateFiles(output).Any(), "nothing was packed");
    }

    [Test]
    public void APackageWithAnotherLibraryThanTheBuiltOneIsRefused()
    {
        using var train = Arrange(packed: "other.dylib");

        var (exit, log) = Pack(train, Path.Combine(train.Root, "out"));

        Expect.That(exit == 1, log);
        Expect.That(
            log.Contains("is not the library that passed the pin check", StringComparison.Ordinal),
            log
        );
    }

    [Test]
    public void TheManifestNamesTheToolchainThatPassedThePinCheck()
    {
        using var train = Arrange(replace: REPLACE_RECORD);
        var output = Path.Combine(train.Root, "out");

        var (exit, log) = Pack(train, output);

        Expect.That(exit == 0, log);
        var manifest = File.ReadAllText(Path.Combine(output, "release-manifest.md"));
        Expect.That(
            manifest.Contains(
                "libmsquic.dylib` was built with: clang: a compiler; sdk: a kit\n",
                StringComparison.Ordinal
            ),
            manifest
        );
        Expect.That(!manifest.Contains("a later compiler", StringComparison.Ordinal), manifest);
    }

    [Test]
    public void ALibraryReplacedAfterItsPinCheckIsNotPacked()
    {
        using var train = Arrange(replace: REPLACE);

        var (exit, log) = Pack(train, Path.Combine(train.Root, "out"));

        Expect.That(exit == 1, log);
        Expect.That(
            log.Contains("is not the library that passed the pin check", StringComparison.Ordinal),
            log
        );
    }

    [Test]
    public void APackageWithoutTheMacOsLibraryIsRefused()
    {
        using var train = Arrange(packed: "");

        var (exit, log) = Pack(train, Path.Combine(train.Root, "out"));

        Expect.That(exit == 1, log);
        Expect.That(log.Contains($"has no {ENTRY}", StringComparison.Ordinal), log);
    }

    [Test]
    public void AFailedMacOsBuildStopsThePack()
    {
        using var train = Arrange(build: "return 2;\n");
        var output = Path.Combine(train.Root, "out");

        var (exit, log) = Pack(train, output);

        Expect.That(exit == 1, log);
        Expect.That(log.Contains("Scripts/BuildMsQuic.cs", StringComparison.Ordinal), log);
        Expect.That(!Directory.EnumerateFiles(output).Any(), "nothing was packed");
    }
}
