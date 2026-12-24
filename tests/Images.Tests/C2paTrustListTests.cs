using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// The trust lists shipped in <c>Codecs\C2paTrust</c>. Each one is pinned by byte length and
/// SHA-256 to the upstream commit recorded in <c>docs/integration-policy.md</c>, so a missing,
/// renamed or edited list fails here before it can change what the badge says.
/// </summary>
public sealed class C2paTrustListTests
{
    public static TheoryData<string, long, string> PinnedLists => new()
    {
        { C2paManifestService.C2paTrustListFileName, 48_995, "95df1be27ad4a45f498855baadd2050de1e3e0aa04ed2a23fc3ff79c60fa4ca3" },
        { C2paManifestService.InterimAnchorsFileName, 44_078, "db57e50b9bd4e4c786cbb91f38fd85e2af6a9d5412438a8cddcc42688df07ae5" },
        { C2paManifestService.InterimAllowedFileName, 241_866, "dfe328032e56f98b83f27f48a3642314124568b9f71ff471dffabf9b307c65d5" },
    };

    [Theory]
    [MemberData(nameof(PinnedLists))]
    public void ShippedList_MatchesItsPinnedLengthAndHash(string fileName, long length, string sha256)
    {
        var path = Path.Combine(SourceTrustDirectory(), fileName);

        Assert.True(File.Exists(path), $"{fileName} is missing from src/Images/Codecs/C2paTrust.");
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(sha256, Sha256(path));
    }

    [Theory]
    [MemberData(nameof(PinnedLists))]
    public void ShippedList_IsCopiedBesideTheApp(string fileName, long length, string sha256)
    {
        // C2paManifestService reads the lists from here when no folder is passed in.
        var path = Path.Combine(AppContext.BaseDirectory, "Codecs", "C2paTrust", fileName);

        Assert.True(File.Exists(path), $"{fileName} is not copied to the build output.");
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(sha256, Sha256(path));
    }

    // Apache-2.0 section 4(a) asks for a copy of the licence with every copy of the interim lists.
    private const string InterimLicenceFileName = "LICENSE-APACHE-2.0.txt";

    [Fact]
    public void InterimListLicence_ShipsBesideTheListsAndIsNamedInTheNotice()
    {
        foreach (var directory in new[] { SourceTrustDirectory(), Path.Combine(AppContext.BaseDirectory, "Codecs", "C2paTrust") })
        {
            var path = Path.Combine(directory, InterimLicenceFileName);
            Assert.True(File.Exists(path), $"{InterimLicenceFileName} is missing from {directory}.");
            Assert.Equal(11_335, new FileInfo(path).Length);
            Assert.Equal("86bdd5dafab77451044b6fd6d2efab23e3410ce658eb097f04c04f4f54aed62f", Sha256(path));
        }

        Assert.Contains(InterimLicenceFileName, File.ReadAllText(Path.Combine(SourceTrustDirectory(), "NOTICE")));
    }

    [Fact]
    public void TrustFolder_HoldsOnlyThePinnedLists()
    {
        string[] expected =
        [
            C2paManifestService.C2paTrustListFileName,
            C2paManifestService.InterimAllowedFileName,
            C2paManifestService.InterimAnchorsFileName,
        ];
        Array.Sort(expected, StringComparer.Ordinal);
        var actual = Directory.EnumerateFiles(SourceTrustDirectory(), "*.pem")
            .Select(path => Path.GetFileName(path)!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(C2paManifestService.C2paTrustListFileName)]
    [InlineData(C2paManifestService.InterimAnchorsFileName)]
    [InlineData(C2paManifestService.InterimAllowedFileName)]
    public void ShippedList_HoldsPublicCertificatesOnly(string fileName)
    {
        var text = File.ReadAllText(Path.Combine(SourceTrustDirectory(), fileName), Encoding.ASCII);
        var labels = Regex.Matches(text, "-----BEGIN ([A-Z0-9 ]+)-----").Select(match => match.Groups[1].Value).ToArray();

        Assert.NotEmpty(labels);
        Assert.All(labels, label => Assert.Equal("CERTIFICATE", label));
        Assert.DoesNotContain("PRIVATE KEY", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Read_WithTheShippedLists_NamesEachListRelativeToTheWorkingDirectory()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("credentialed.jpg", "fake image bytes");
        var expectedDirectory = Path.Combine(AppContext.BaseDirectory, "Codecs", "C2paTrust");
        var runs = new List<ProcessStartInfo>();

        var result = C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: psi =>
            {
                runs.Add(psi);
                return psi.ArgumentList.Contains(C2paManifestService.InterimAnchorsFileName)
                    ? (0, SignedManifest("\"validation_state\": \"Trusted\""), "")
                    : (0, SignedManifest(UntrustedValidation), "");
            });

        Assert.Equal(C2paTrustLevel.TrustedInterim, result.TrustLevel);
        Assert.Equal(2, runs.Count);
        Assert.Equal(
            ["trust", "--trust_anchors", C2paManifestService.C2paTrustListFileName],
            TrustArguments(runs[0]));
        Assert.Equal(
            ["trust", "--trust_anchors", C2paManifestService.InterimAnchorsFileName, "--allowed_list", C2paManifestService.InterimAllowedFileName],
            TrustArguments(runs[1]));

        foreach (var run in runs)
        {
            Assert.Equal(expectedDirectory, run.WorkingDirectory);
            foreach (var list in TrustArguments(run).Where(argument => argument.EndsWith(".pem", StringComparison.Ordinal)))
            {
                // c2patool reads a path with a drive letter as a URL, so a list is only ever a
                // bare name that resolves inside the working directory.
                Assert.False(Path.IsPathRooted(list), $"{list} is passed as a rooted path.");
                Assert.True(File.Exists(Path.Combine(run.WorkingDirectory, list)), $"{list} does not resolve in the working directory.");
            }

            Assert.DoesNotContain(run.ArgumentList, argument => argument.Contains("://", StringComparison.Ordinal));
            Assert.False(run.EnvironmentVariables.ContainsKey("C2PATOOL_TRUST_LIST_URI"));
        }
    }

    [Fact]
    public void Read_SignerOnTheC2paList_IsTrustedWithoutCheckingTheInterimList()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("credentialed.jpg", "fake image bytes");
        var runs = new List<ProcessStartInfo>();

        var result = C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: psi =>
            {
                runs.Add(psi);
                return (0, SignedManifest("\"validation_state\": \"Trusted\""), "");
            });

        Assert.Equal(C2paTrustLevel.Trusted, result.TrustLevel);
        var run = Assert.Single(runs);
        Assert.Contains(C2paManifestService.C2paTrustListFileName, run.ArgumentList);
    }

    private const string UntrustedValidation =
        "\"validation_state\": \"Valid\", \"validation_results\": { \"activeManifest\": { \"failure\": [ { \"code\": \"signingCredential.untrusted\" } ] } }";

    private static string[] TrustArguments(ProcessStartInfo psi)
    {
        var arguments = psi.ArgumentList.ToArray();
        var start = Array.IndexOf(arguments, "trust");
        return start < 0 ? [] : arguments[start..];
    }

    private static string SignedManifest(string validation) => $$"""
        {
          "active_manifest": "urn:uuid:test",
          "manifests": {
            "urn:uuid:test": { "claim_generator": "test", "signature_info": { "issuer": "test" } }
          },
          {{validation}}
        }
        """;

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string SourceTrustDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                return Path.Combine(directory.FullName, "src", "Images", "Codecs", "C2paTrust");
            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
