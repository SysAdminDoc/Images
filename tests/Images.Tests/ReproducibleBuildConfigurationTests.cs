using System.IO;
using System.Text.Json;
using System.Xml.Linq;

namespace Images.Tests;

public sealed class ReproducibleBuildConfigurationTests
{
    [Fact]
    public void RepositoryPinsSdkPackagesAndSbomTool()
    {
        var root = RepositoryRoot();

        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var sdk = globalJson.RootElement.GetProperty("sdk");
        Assert.Equal("10.0.405", sdk.GetProperty("version").GetString());
        Assert.Equal("latestPatch", sdk.GetProperty("rollForward").GetString());
        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());

        var buildProperties = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        Assert.Equal(
            "true",
            buildProperties.Descendants("RestorePackagesWithLockFile").Single().Value,
            ignoreCase: true);

        AssertLockFile(Path.Combine(root, "src", "Images", "packages.lock.json"));
        AssertLockFile(Path.Combine(root, "src", "Images.DecodeHost", "packages.lock.json"));
        AssertLockFile(Path.Combine(root, "src", "Images.ScriptHost", "packages.lock.json"));
        AssertLockFile(Path.Combine(root, "tests", "Images.Benchmarks", "packages.lock.json"));
        AssertLockFile(Path.Combine(root, "tests", "Images.CodecProbe", "packages.lock.json"));
        AssertLockFile(Path.Combine(root, "tests", "Images.Tests", "packages.lock.json"));

        using var toolManifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, ".config", "dotnet-tools.json")));
        var cycloneDx = toolManifest.RootElement.GetProperty("tools").GetProperty("cyclonedx");
        Assert.Equal("6.2.0", cycloneDx.GetProperty("version").GetString());
        Assert.False(cycloneDx.GetProperty("rollForward").GetBoolean());
        Assert.Equal("dotnet-CycloneDX", cycloneDx.GetProperty("commands")[0].GetString());
    }

    [Fact]
    public void ReleaseScriptsEnforcePinnedInputs()
    {
        var root = RepositoryRoot();
        var readiness = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseReadiness.ps1"));
        var sbom = File.ReadAllText(Path.Combine(root, "scripts", "New-Sbom.ps1"));

        Assert.Contains("dotnet restore $slnPath --locked-mode", readiness, StringComparison.Ordinal);
        Assert.Contains("dotnet --version", readiness, StringComparison.Ordinal);
        Assert.Contains("Read-RepoText \"global.json\" | ConvertFrom-Json).sdk.version", readiness, StringComparison.Ordinal);
        Assert.Contains("dotnet tool restore --tool-manifest $toolManifestPath", sbom, StringComparison.Ordinal);
        Assert.Contains("dotnet tool run dotnet-CycloneDX", sbom, StringComparison.Ordinal);
        Assert.DoesNotContain("& dotnet-CycloneDX", sbom, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishingTheViewer_AlsoPublishesTheDecodeHostBesideIt()
    {
        var root = RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src", "Images", "Images.csproj"));
        var target = project.Descendants("Target").Single(t => (string?)t.Attribute("Name") == "PublishDecodeHost");

        Assert.Equal("Publish", (string?)target.Attribute("AfterTargets"));
        var publish = target.Elements("MSBuild").Single();
        Assert.Equal(@"..\Images.DecodeHost\Images.DecodeHost.csproj", (string?)publish.Attribute("Projects"));
        Assert.Equal("Publish", (string?)publish.Attribute("Targets"));
        Assert.Contains("SelfContained=$(SelfContained)", (string?)publish.Attribute("Properties"), StringComparison.Ordinal);
        Assert.Contains("Images.DecodeHost.exe", (string?)target.Descendants("_DecodeHostFile").Single().Attribute("Include"), StringComparison.Ordinal);
        Assert.Equal("$(PublishDir)", (string?)target.Elements("Copy").Single().Attribute("DestinationFolder"));

        var solution = File.ReadAllText(Path.Combine(root, "Images.sln"));
        Assert.Contains(@"src\Images.DecodeHost\Images.DecodeHost.csproj", solution, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishingTheViewer_AlsoPublishesTheScriptHostBesideIt_AndOnlyTheHostCarriesRoslyn()
    {
        var root = RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src", "Images", "Images.csproj"));
        var target = project.Descendants("Target").Single(t => (string?)t.Attribute("Name") == "PublishScriptHost");

        Assert.Equal("Publish", (string?)target.Attribute("AfterTargets"));
        var publish = target.Elements("MSBuild").Single();
        Assert.Equal(@"..\Images.ScriptHost\Images.ScriptHost.csproj", (string?)publish.Attribute("Projects"));
        Assert.Contains("SelfContained=$(SelfContained)", (string?)publish.Attribute("Properties"), StringComparison.Ordinal);
        var copied = target.Descendants("_ScriptHostFile").Select(item => (string?)item.Attribute("Include")).ToList();
        Assert.Contains(copied, include => include!.Contains("Images.ScriptHost.exe", StringComparison.Ordinal));
        Assert.Contains(copied, include => include!.EndsWith("Microsoft.CodeAnalysis*.dll", StringComparison.Ordinal));
        // Only named files are copied: the host's whole publish folder would overwrite the viewer's.
        Assert.DoesNotContain(copied, include => include!.Contains("**", StringComparison.Ordinal) || include!.EndsWith(")*", StringComparison.Ordinal));
        Assert.Equal("$(PublishDir)", (string?)target.Elements("Copy").Single().Attribute("DestinationFolder"));

        Assert.DoesNotContain("Microsoft.CodeAnalysis", File.ReadAllText(Path.Combine(root, "src", "Images", "Images.csproj")).Replace(
            "Microsoft.CodeAnalysis*.dll", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var host = XDocument.Load(Path.Combine(root, "src", "Images.ScriptHost", "Images.ScriptHost.csproj"));
        Assert.Equal("5.13.0", (string?)host.Descendants("PackageReference")
            .Single(reference => (string?)reference.Attribute("Include") == "Microsoft.CodeAnalysis.CSharp.Scripting").Attribute("Version"));
        Assert.Empty(host.Descendants("ProjectReference"));
        Assert.Contains("src/Images.ScriptHost/packages.lock.json text eol=lf", File.ReadAllText(Path.Combine(root, ".gitattributes")), StringComparison.Ordinal);
        Assert.Contains(@"src\Images.ScriptHost\Images.ScriptHost.csproj", File.ReadAllText(Path.Combine(root, "Images.sln")), StringComparison.Ordinal);
    }

    [Fact]
    public void Benchmarks_KeepNetVipsOutOfTheRelease()
    {
        var root = RepositoryRoot();
        var benchmarks = XDocument.Load(Path.Combine(root, "tests", "Images.Benchmarks", "Images.Benchmarks.csproj"));
        Assert.Equal("false", benchmarks.Descendants("IsPublishable").Single().Value, ignoreCase: true);
        Assert.Contains(benchmarks.Descendants("PackageReference"), package => (string?)package.Attribute("Include") == "NetVips");

        // The viewer and its decode and script hosts are what the release publishes; none may pull NetVips in.
        foreach (var released in new[] { Path.Combine("src", "Images"), Path.Combine("src", "Images.DecodeHost"), Path.Combine("src", "Images.ScriptHost") })
        {
            var folder = Path.Combine(root, released);
            foreach (var file in Directory.GetFiles(folder, "*.csproj").Append(Path.Combine(folder, "packages.lock.json")))
            {
                var text = File.ReadAllText(file);
                Assert.DoesNotContain("NetVips", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Images.Benchmarks", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        var attributes = File.ReadAllText(Path.Combine(root, ".gitattributes"));
        Assert.Contains("tests/Images.Benchmarks/packages.lock.json text eol=lf", attributes, StringComparison.Ordinal);
    }

    [Fact]
    public void TheViewerRunsWorkstationBackgroundGc_AndItsReleasePublishIsPrecompiled()
    {
        using var runtimeConfig = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Images.runtimeconfig.json")));
        var properties = runtimeConfig.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        Assert.False(properties.GetProperty("System.GC.Server").GetBoolean());
        Assert.True(properties.GetProperty("System.GC.Concurrent").GetBoolean());

        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Images", "Images.csproj"));
        var readyToRun = project.Descendants("PublishReadyToRun").Single();
        Assert.Equal("true", readyToRun.Value);
        var condition = (string?)readyToRun.Parent!.Attribute("Condition") ?? "";
        Assert.Contains("'$(Configuration)' == 'Release'", condition, StringComparison.Ordinal);
        Assert.Contains("'$(RuntimeIdentifier)' == 'win-x64'", condition, StringComparison.Ordinal);
    }

    private static void AssertLockFile(string path)
    {
        Assert.True(File.Exists(path), $"NuGet lock file is missing: {path}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
        Assert.NotEmpty(document.RootElement.GetProperty("dependencies").EnumerateObject());
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
