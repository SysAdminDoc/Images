using System.Diagnostics;
using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class C2paManifestServiceTests
{
    [Fact]
    public void ParseManifestJson_ReadsActiveManifestAndClaims()
    {
        var json = """
        {
          "active_manifest": "urn:uuid:abc123",
          "manifests": {
            "urn:uuid:abc123": {
              "title": "photo.jpg",
              "format": "image/jpeg",
              "instance_id": "xmp:iid:12345",
              "claim_generator": "Adobe Photoshop 26.0",
              "signature_info": {
                "issuer": "Adobe Inc.",
                "time": "2026-01-15T10:30:00Z"
              },
              "assertions": [
                {
                  "label": "c2pa.actions",
                  "data": {
                    "actions": [
                      { "action": "c2pa.created" },
                      { "action": "c2pa.edited" }
                    ]
                  }
                },
                {
                  "label": "c2pa.hash.data",
                  "data": { "name": "sha256" }
                }
              ],
              "ingredients": [
                {
                  "title": "original.jpg",
                  "format": "image/jpeg",
                  "relationship": "parentOf"
                }
              ]
            }
          }
        }
        """;

        var result = C2paManifestService.ParseManifestJson(json);

        Assert.Equal(C2paStatus.Found, result.Status);
        Assert.True(result.HasCredentials);
        Assert.Equal("urn:uuid:abc123", result.ActiveManifestLabel);
        Assert.Single(result.Claims);

        var claim = result.Claims[0];
        Assert.Equal("urn:uuid:abc123", claim.Label);
        Assert.Equal("photo.jpg", claim.Title);
        Assert.Equal("image/jpeg", claim.Format);
        Assert.Equal("Adobe Photoshop 26.0", claim.ClaimGenerator);
        Assert.Equal("2026-01-15T10:30:00Z", claim.SignatureDate);
        Assert.Equal("Adobe Inc.", claim.SignatureIssuer);
        Assert.Equal(2, claim.Assertions.Count);
        Assert.Contains("Created", claim.Assertions[0].Summary);
        Assert.Single(claim.Ingredients);
        Assert.Equal("original.jpg", claim.Ingredients[0].Title);
    }

    [Fact]
    public void ParseManifestJson_EmptyManifests_ReturnsNoManifest()
    {
        var json = """{ "active_manifest": null, "manifests": {} }""";

        var result = C2paManifestService.ParseManifestJson(json);

        Assert.Equal(C2paStatus.NoManifest, result.Status);
        Assert.False(result.HasCredentials);
    }

    [Fact]
    public void ParseManifestJson_InvalidJson_ReturnsError()
    {
        var result = C2paManifestService.ParseManifestJson("not json at all");

        Assert.Equal(C2paStatus.Error, result.Status);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public void ParseManifestJson_MultipleManifests_PicksActiveByLabel()
    {
        var json = """
        {
          "active_manifest": "urn:uuid:second",
          "manifests": {
            "urn:uuid:first": {
              "claim_generator": "Camera Firmware",
              "signature_info": { "issuer": "Sony" }
            },
            "urn:uuid:second": {
              "claim_generator": "Lightroom Classic 14.0",
              "signature_info": { "issuer": "Adobe Inc." }
            }
          }
        }
        """;

        var result = C2paManifestService.ParseManifestJson(json);

        Assert.Equal(C2paStatus.Found, result.Status);
        Assert.Equal(2, result.Claims.Count);
        Assert.Equal("urn:uuid:second", result.ActiveManifestLabel);
    }

    [Fact]
    public void ParseManifestJson_ValidationFailures_SetInvalidTrustLevel()
    {
        var json = """
        {
          "active_manifest": "urn:uuid:test",
          "manifests": {
            "urn:uuid:test": {
              "claim_generator": "test",
              "signature_info": { "issuer": "test" }
            }
          },
          "validation_status": [
            { "code": "assertion.hashedURI.failure" }
          ]
        }
        """;

        var result = C2paManifestService.ParseManifestJson(json);

        Assert.Equal(C2paStatus.Found, result.Status);
        Assert.Equal(C2paTrustLevel.Invalid, result.TrustLevel);
    }

    [Fact]
    public void PlanExportHandoff_WhenTargetFormatIsUnsupported_OmitsWithoutInspectingSource()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("credentialed.jpg", "fake image bytes");
        var inspected = false;

        var result = C2paManifestService.PlanExportHandoff(
            source,
            ".bmp",
            readManifest: _ =>
            {
                inspected = true;
                return FoundCredentials();
            },
            inspectRuntime: () => throw new InvalidOperationException("runtime should not be inspected"),
            inspectWriter: C2paExportWriterRuntimeStatus.NotConfigured);

        Assert.Equal(C2paExportAction.Omit, result.Action);
        Assert.Equal(C2paExportReason.TargetFormatUnsupported, result.Reason);
        Assert.False(inspected);
    }

    [Fact]
    public void PlanExportHandoff_WhenRuntimeUnavailable_OmitsWithoutReadingManifest()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("credentialed.jpg", "fake image bytes");
        var inspected = false;

        var result = C2paManifestService.PlanExportHandoff(
            source,
            ".png",
            readManifest: _ =>
            {
                inspected = true;
                return FoundCredentials();
            },
            inspectRuntime: () => C2paToolRuntimeStatus.Missing("c2patool not found"),
            inspectWriter: C2paExportWriterRuntimeStatus.NotConfigured);

        Assert.Equal(C2paExportAction.Omit, result.Action);
        Assert.Equal(C2paExportReason.InspectionRuntimeUnavailable, result.Reason);
        Assert.True(result.RequiresAttention);
        Assert.False(inspected);
    }

    [Fact]
    public void PlanExportHandoff_WhenSourceHasNoManifest_ReportsNoWrite()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("plain.jpg", "fake image bytes");

        var result = C2paManifestService.PlanExportHandoff(
            source,
            ".png",
            readManifest: _ => C2paInspectionResult.NoManifest("No manifest"),
            inspectRuntime: ReadyRuntime,
            inspectWriter: C2paExportWriterRuntimeStatus.NotConfigured);

        Assert.Equal(C2paExportAction.Omit, result.Action);
        Assert.Equal(C2paExportReason.SourceHasNoManifest, result.Reason);
        Assert.False(result.RequiresAttention);
        Assert.False(result.HasSourceCredentials);
        Assert.Contains("No source Content Credentials", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanExportHandoff_WhenSourceHasManifestButNoWriter_ReportsOmission()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("credentialed.jpg", "fake image bytes");

        var result = C2paManifestService.PlanExportHandoff(
            source,
            ".png",
            readManifest: _ => FoundCredentials(),
            inspectRuntime: ReadyRuntime,
            inspectWriter: C2paExportWriterRuntimeStatus.NotConfigured);

        Assert.Equal(C2paExportAction.Omit, result.Action);
        Assert.Equal(C2paExportReason.WriterNotConfigured, result.Reason);
        Assert.True(result.HasSourceCredentials);
        Assert.True(result.RequiresAttention);
        Assert.Contains("will not copy stale", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlanExportHandoff_WhenApprovedWriterIsAvailable_ReportsWriteHandoff()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("credentialed.jpg", "fake image bytes");

        var result = C2paManifestService.PlanExportHandoff(
            source,
            ".png",
            readManifest: _ => FoundCredentials(),
            inspectRuntime: ReadyRuntime,
            inspectWriter: () => C2paExportWriterRuntimeStatus.ApprovedRuntime("test signer", "ready"));

        Assert.Equal(C2paExportAction.WriteWithRuntime, result.Action);
        Assert.Equal(C2paExportReason.ReadyToWrite, result.Reason);
        Assert.True(result.WillWrite);
        Assert.Contains("test signer", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_UnsupportedExtension_ReturnsNoManifest()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("test.bmp", "not a c2pa-supported file");

        var result = C2paManifestService.Read(
            path,
            executableOverride: null,
            processRunner: null);

        Assert.Equal(C2paStatus.NoManifest, result.Status);
        Assert.Contains("does not support", result.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_MissingFile_ReturnsNoManifest()
    {
        var result = C2paManifestService.Read(
            "/nonexistent/path.jpg",
            executableOverride: null,
            processRunner: null);

        Assert.Equal(C2paStatus.NoManifest, result.Status);
    }

    // Table 4 of the C2PA 2.2 specification.
    public static TheoryData<string> SpecFailureCodes => new(
        "algorithm.unsupported", "assertion.action.ingredientMismatch", "assertion.action.malformed",
        "assertion.action.redacted", "assertion.action.redactionMismatch", "assertion.bmffHash.malformed",
        "assertion.bmffHash.mismatch", "assertion.boxesHash.malformed", "assertion.boxesHash.mismatch",
        "assertion.boxesHash.unknownBox", "assertion.cbor.invalid", "assertion.collectionHash.incorrectFileCount",
        "assertion.collectionHash.invalidURI", "assertion.collectionHash.malformed", "assertion.collectionHash.mismatch",
        "assertion.dataHash.malformed", "assertion.dataHash.mismatch", "assertion.dataHash.redacted",
        "assertion.hashedURI.mismatch", "assertion.inaccessible", "assertion.ingredient.malformed",
        "assertion.json.invalid", "assertion.missing", "assertion.multiAssetHash.malformed",
        "assertion.multiAssetHash.missingPart", "assertion.multiAssetHash.mismatch", "assertion.multipleHardBindings",
        "assertion.notRedacted", "assertion.outsideManifest", "assertion.selfRedacted",
        "assertion.timestamp.malformed", "assertion.undeclared", "claim.cbor.invalid", "claim.hardBindings.missing",
        "claim.malformed", "claim.missing", "claim.multiple", "claimSignature.missing", "claimSignature.mismatch",
        "claimSignature.outsideValidity", "general.error", "hashedURI.missing", "hashedURI.mismatch",
        "ingredient.claimSignature.missing", "ingredient.claimSignature.mismatch", "ingredient.manifest.missing",
        "ingredient.manifest.mismatch", "manifest.compressed.invalid", "manifest.inaccessible",
        "manifest.multipleParents", "manifest.timestamp.invalid", "manifest.timestamp.wrongParents",
        "manifest.update.invalid", "manifest.update.wrongParents", "signingCredential.invalid",
        "signingCredential.ocsp.revoked", "signingCredential.ocsp.unknown", "signingCredential.untrusted");

    [Theory]
    [MemberData(nameof(SpecFailureCodes))]
    public void ParseManifestJson_SpecFailureCode_IsNeverShownAsSigned(string code)
    {
        var result = C2paManifestService.ParseManifestJson(SignedManifest(
            $$"""
            "validation_results": { "activeManifest": { "success": [], "failure": [ { "code": "{{code}}" } ] } }
            """));

        var expected = code switch
        {
            "signingCredential.untrusted" => C2paTrustLevel.SignedUntrusted,
            "signingCredential.ocsp.revoked" => C2paTrustLevel.Revoked,
            "algorithm.unsupported" => C2paTrustLevel.Unverifiable,
            _ => C2paTrustLevel.Invalid,
        };
        Assert.Equal(expected, result.TrustLevel);
    }

    [Fact]
    public void ParseManifestJson_CawgFixtureOutput_IsAnUntrustedSignerWithAnUnverifiedCreator()
    {
        var result = C2paManifestService.ParseManifestJson(CawgFixtureOutput(), C2paTrustListKind.C2pa);

        Assert.Equal(C2paStatus.Found, result.Status);
        Assert.Equal(C2paTrustLevel.SignedUntrusted, result.TrustLevel);
        Assert.True(result.IdentityUnverified);
    }

    // V140-291: c2patool 0.29.1 reads manifests in JPEG XL and DNG; each fixture is its own output
    // for a file of that kind signed with its sample key (Fixtures\c2pa\README.txt).
    [Theory]
    [InlineData("signed.jxl", "signed-test.jxl.c2patool-0.29.1.json")]
    [InlineData("signed.dng", "signed-test.dng.c2patool-0.29.1.json")]
    public void Read_AJpegXlOrDngWithAManifest_ShowsItsProvenance_AndNamesEachActionsSource(string fileName, string fixture)
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile(fileName, "fake image bytes");
        var output = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "c2pa", fixture));
        var ran = false;

        var result = C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: _ =>
            {
                ran = true;
                return (0, output, "");
            },
            trustListDirectory: temp.Path);

        Assert.True(ran);
        Assert.Equal(C2paStatus.Found, result.Status);
        Assert.Equal(C2paTrustLevel.SignedUntrusted, result.TrustLevel);
        var actions = Assert.Single(result.Claims).Assertions.Single(assertion => assertion.Label.StartsWith("c2pa.actions", StringComparison.Ordinal));
        Assert.Equal("Created (Digital camera capture), Edited (Composite with AI-generated parts)", actions.Summary);
    }

    // V140-369: C2PA 2.5's actions in plain words; c2pa.removed reads as its replacement c2pa.deleted.
    [Theory]
    [InlineData("c2pa.created", "Created")]
    [InlineData("c2pa.edited", "Edited")]
    [InlineData("c2pa.deleted", "Removed part of the content")]
    [InlineData("c2pa.removed", "Removed part of the content")]
    [InlineData("c2pa.reviewed", "Reviewed")]
    [InlineData("com.vendor.x", "com.vendor.x")]
    public void DescribeAction_GivesStandardActionsPlainWords_AndShowsOthersAsWritten(string action, string expected)
        => Assert.Equal(expected, C2paManifestService.DescribeAction(action));

    // V140-334: the container can't open the user's folders, so c2patool is handed copies of the
    // picture and the settings file in a run folder that's gone once the read is done.
    [Fact]
    public void Read_HandsC2paToolCopiesInARunFolder_AndRemovesItAfter()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("photo.jpg", "fake image bytes");
        string? picture = null;
        string? settings = null;
        var copiedBytes = "";

        C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: psi =>
            {
                picture = psi.ArgumentList[0];
                settings = psi.ArgumentList[2];
                copiedBytes = File.ReadAllText(picture);
                return (1, "", "Error: No claim found");
            },
            trustListDirectory: temp.Path);

        Assert.NotNull(picture);
        Assert.NotEqual(path, picture, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("photo.jpg", Path.GetFileName(picture));
        Assert.Equal("fake image bytes", copiedBytes);
        var run = Path.GetDirectoryName(picture)!;
        Assert.Equal(run, Path.GetDirectoryName(settings), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(C2paManifestService.RunFolderName, Path.GetFileName(Path.GetDirectoryName(run)));
        Assert.False(Directory.Exists(run));
        Assert.True(File.Exists(path));
    }

    // V140-303: c2patool reads manifests only from the container form of JPEG XL. Both files are
    // cjxl's lossless 8 x 8 output, made without and with --container=1; c2patool 0.29.1 answers
    // the first with "JPEG XL naked codestream cannot contain C2PA manifests", the second with
    // "No claim found".
    [Fact]
    public void Read_ABareJpegXlCodestream_SaysItCantHoldCredentials_AndAContainerWithoutOneFindsNone()
    {
        using var temp = TestDirectory.Create();
        const string codestream = "ff0a414024080001006c004b188b1500d48831deddc53bc0dee1bc00c0fb3cd92015059c062c";
        var bare = Path.Combine(temp.Path, "bare.jxl");
        var boxed = Path.Combine(temp.Path, "boxed.jxl");
        File.WriteAllBytes(bare, Convert.FromHexString(codestream));
        File.WriteAllBytes(boxed, Convert.FromHexString(
            "0000000c4a584c200d0a870a00000014667479706a786c20000000006a786c200000002e6a786c63" + codestream));
        var ran = new List<string>();
        C2paInspectionResult ReadWithTool(string path) => C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: psi =>
            {
                ran.Add(Path.GetFileName(psi.ArgumentList[0]));
                return (1, "", "Error: No claim found");
            },
            trustListDirectory: temp.Path);

        var bareResult = ReadWithTool(bare);
        var boxedResult = ReadWithTool(boxed);

        Assert.Equal((C2paStatus.NoManifest, true), (bareResult.Status, bareResult.CannotHoldCredentials));
        Assert.Equal(Images.Localization.Strings.C2paJxlCodestreamCannotHold, bareResult.ErrorMessage);
        Assert.Equal((C2paStatus.NoManifest, false), (boxedResult.Status, boxedResult.CannotHoldCredentials));
        Assert.Equal("No C2PA content credentials found in this file.", boxedResult.ErrorMessage);
        Assert.Equal(["boxed.jxl"], ran);

        // An export from the bare file says why it carries none, instead of "none found".
        var handoff = C2paManifestService.PlanExportHandoff(
            bare,
            ".png",
            readManifest: ReadWithTool,
            inspectRuntime: ReadyRuntime,
            inspectWriter: C2paExportWriterRuntimeStatus.NotConfigured);
        Assert.Equal(C2paExportReason.SourceHasNoManifest, handoff.Reason);
        Assert.StartsWith(Images.Localization.Strings.C2paJxlCodestreamCannotHold, handoff.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("No source Content Credentials", handoff.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ADigitalSourceType_IsNamedInWords_OrByTheLastPartOfItsAddress()
    {
        // The CAWG fixture's own value starts with a space.
        Assert.Equal("Digital camera capture", C2paManifestService.DescribeDigitalSourceType(" http://cv.iptc.org/newscodes/digitalsourcetype/digitalCapture"));
        Assert.Equal("Generated by AI", C2paManifestService.DescribeDigitalSourceType("http://cv.iptc.org/newscodes/digitalsourcetype/trainedAlgorithmicMedia"));
        Assert.Equal("virtualRecording", C2paManifestService.DescribeDigitalSourceType("http://cv.iptc.org/newscodes/digitalsourcetype/virtualRecording"));
    }

    [Theory]
    [InlineData("assertion.dataHash.mismatch")]
    [InlineData("claimSignature.mismatch")]
    [InlineData("cawg.ica.signature_mismatch")]
    public void ParseManifestJson_IdentityFailureBesideAnyOtherFailure_IsStillInvalid(string otherCode)
    {
        var result = C2paManifestService.ParseManifestJson(SignedManifest(
            $$"""
            "validation_results": { "activeManifest": { "failure": [
              { "code": "signingCredential.untrusted" },
              { "code": "cawg.x509.credential.untrusted" },
              { "code": "{{otherCode}}" } ] } }
            """));

        Assert.Equal(C2paTrustLevel.Invalid, result.TrustLevel);
    }

    // V140-388: a signing algorithm the validator can't check yet is its own state, even when
    // c2patool calls the manifest Invalid, and a real failure beside it still reads Invalid.
    [Theory]
    [InlineData("", C2paTrustLevel.Unverifiable)]
    [InlineData(", { \"code\": \"signingCredential.untrusted\" }", C2paTrustLevel.Unverifiable)]
    [InlineData(", { \"code\": \"assertion.dataHash.mismatch\" }", C2paTrustLevel.Invalid)]
    public void ParseManifestJson_AnAlgorithmTheValidatorCantCheck_IsNeverShownAsInvalidOrValid(string besides, C2paTrustLevel expected)
    {
        var result = C2paManifestService.ParseManifestJson(SignedManifest(
            $$"""
            "validation_state": "Invalid",
            "validation_results": { "activeManifest": { "failure": [ { "code": "algorithm.unsupported" }{{besides}} ] } }
            """));

        Assert.Equal(expected, result.TrustLevel);
    }

    internal static string CawgFixtureOutput()
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "c2pa", "C_with_CAWG_data.c2patool-0.29.1.json"));

    [Fact]
    public void ParseManifestJson_OlderStatusList_TreatsAnUnlistedCodeAsAFailure()
    {
        var tampered = C2paManifestService.ParseManifestJson(SignedManifest(
            """
            "validation_status": [ { "code": "signingCredential.ocsp.skipped" }, { "code": "assertion.dataHash.mismatch" } ]
            """));
        var clean = C2paManifestService.ParseManifestJson(SignedManifest(
            """
            "validation_status": [ { "code": "claimSignature.validated" }, { "code": "timeStamp.untrusted" } ]
            """));

        Assert.Equal(C2paTrustLevel.Invalid, tampered.TrustLevel);
        Assert.Equal(C2paTrustLevel.Signed, clean.TrustLevel);
    }

    [Fact]
    public void Read_UntrustedOnTheC2paList_ChecksTheFrozenInterimList()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("credentialed.jpg", "fake image bytes");
        var trust = Directory.CreateDirectory(Path.Combine(temp.Path, "trust")).FullName;
        File.WriteAllText(Path.Combine(trust, C2paManifestService.C2paTrustListFileName), "anchors");
        File.WriteAllText(Path.Combine(trust, C2paManifestService.InterimAnchorsFileName), "anchors");
        var runs = new List<ProcessStartInfo>();

        var result = C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: psi =>
            {
                runs.Add(psi);
                return psi.ArgumentList.Contains(C2paManifestService.InterimAnchorsFileName)
                    ? (0, SignedManifest("\"validation_state\": \"Trusted\""), "")
                    : (0, SignedManifest("\"validation_state\": \"Valid\", \"validation_results\": { \"activeManifest\": { \"failure\": [ { \"code\": \"signingCredential.untrusted\" } ] } }"), "");
            },
            trustListDirectory: trust);

        Assert.Equal(C2paTrustLevel.TrustedInterim, result.TrustLevel);
        Assert.Equal(2, runs.Count);
        Assert.Contains(C2paManifestService.C2paTrustListFileName, runs[0].ArgumentList);
        Assert.All(runs, psi => Assert.Equal(trust, psi.WorkingDirectory));
        Assert.All(runs, psi => Assert.False(psi.EnvironmentVariables.ContainsKey("C2PATOOL_TRUST_ANCHORS")));
    }

    [Theory]
    [InlineData("c2patool 0.27.23", true)]
    [InlineData("c2patool 0.26.10", true)]
    [InlineData("c2patool 0.28.0", false)]
    [InlineData("c2patool 0.29.1", false)]
    [InlineData("c2patool", true)]
    [InlineData(null, true)]
    public void IsTooOld_ComparesAgainstTheFixedRelease(string? version, bool expected)
        => Assert.Equal(expected, C2paManifestService.IsTooOld(version));

    [Fact]
    public void SettingsFolder_LosesTrustFilesTheToolWouldLoadOnItsOwn()
    {
        using var temp = TestDirectory.Create();
        var planted = C2paManifestService.AutoLoadedTrustFileNames.Select(name => temp.WriteFile(name, "planted")).ToList();
        var mine = temp.WriteFile("notes.txt", "kept");

        var settings = C2paManifestService.EnsureNoRemoteManifestSettingsFile(temp.Path);

        Assert.True(File.Exists(settings));
        Assert.All(planted, path => Assert.False(File.Exists(path)));
        Assert.True(File.Exists(mine));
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

    [Fact]
    public void Read_PassesNoRemoteSettingsAndRecordsC2paInvocation()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("plain.jpg", "fake image bytes");
        ProcessStartInfo? captured = null;
        byte[]? settingsBytes = null;
        var previousMarshalling = NetworkEgressService.DisableDispatcherMarshallingForTests;
        NetworkEgressService.DisableDispatcherMarshallingForTests = true;
        NetworkEgressService.Clear();

        try
        {
            var result = C2paManifestService.Read(
                path,
                executableOverride: @"C:\Tools\c2patool.exe",
                processRunner: psi =>
                {
                    captured = psi;
                    // The settings copy lives in the run folder, which goes once the read is done.
                    var settingsIndex = psi.ArgumentList.IndexOf("--settings");
                    if (settingsIndex >= 0 && settingsIndex + 1 < psi.ArgumentList.Count)
                        settingsBytes = File.ReadAllBytes(psi.ArgumentList[settingsIndex + 1]);
                    return (0, "", "");
                });

            Assert.Equal(C2paStatus.NoManifest, result.Status);
            Assert.NotNull(captured);
            Assert.NotNull(settingsBytes);
            Assert.NotEqual((byte)0xEF, settingsBytes[0]);
            var settingsJson = System.Text.Encoding.UTF8.GetString(settingsBytes);
            Assert.Contains("\"remote_manifest_fetch\": false", settingsJson, StringComparison.Ordinal);
            Assert.Contains("\"ocsp_fetch\": false", settingsJson, StringComparison.Ordinal);
            Assert.Contains(NetworkEgressService.Entries, entry =>
                entry.Url == "process://c2patool/inspect" &&
                entry.Purpose.Contains("remote manifest fetch disabled", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            NetworkEgressService.Clear();
            NetworkEgressService.DisableDispatcherMarshallingForTests = previousMarshalling;
        }
    }

    [Fact]
    public void Read_WhenC2paToolReportsTrustAnchorNotFound_ReturnsError()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("credentialed.jpg", "fake image bytes");

        var result = C2paManifestService.Read(
            path,
            executableOverride: @"C:\Tools\c2patool.exe",
            processRunner: _ => (1, "", "trust anchor not found"));

        Assert.Equal(C2paStatus.Error, result.Status);
        Assert.Contains("trust anchor not found", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static C2paToolRuntimeStatus ReadyRuntime() => new(
        Available: true,
        ExecutablePath: @"C:\Tools\c2patool.exe",
        Source: "test",
        Version: "test",
        Sha256: "sha256:test",
        StatusText: "c2patool ready");

    private static C2paInspectionResult FoundCredentials() => new(
        Status: C2paStatus.Found,
        TrustLevel: C2paTrustLevel.Signed,
        ActiveManifestLabel: "urn:uuid:test",
        Claims:
        [
            new C2paClaim(
                Label: "urn:uuid:test",
                Title: "credentialed.jpg",
                Format: "image/jpeg",
                InstanceId: "xmp:iid:test",
                ClaimGenerator: "test",
                SignatureDate: "2026-06-30T00:00:00Z",
                SignatureIssuer: "test issuer",
                Assertions: [],
                Ingredients: [])
        ],
        ErrorMessage: null,
        RawJson: "{}");
}
