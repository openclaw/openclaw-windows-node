namespace OpenClaw.Tray.Tests;

public sealed class ReleaseSigningWorkflowTests
{
    [Fact]
    public void FixedWorkerSigningPrecedesManifestEmbeddingInEveryDistribution()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var targets = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "FileWorker.Build.targets"));
        var signing = workflow[workflow.IndexOf("  sign-cleanup-host:", StringComparison.Ordinal)..
            workflow.IndexOf("  build-x64:", StringComparison.Ordinal)];
        Assert.True(signing.IndexOf("name: Publish fixed workers before signing", StringComparison.Ordinal) <
            signing.IndexOf("name: Sign fixed workers before manifest generation", StringComparison.Ordinal));
        Assert.True(signing.IndexOf("name: Sign fixed workers before manifest generation", StringComparison.Ordinal) <
            signing.IndexOf("name: Verify signed workers and generate manifests", StringComparison.Ordinal));
        Assert.Contains("@('OpenClaw.FileWorker.exe', 'OpenClaw.FileWorker.dll')", signing);
        Assert.Contains("-RequireSignedWorker", signing);
        Assert.Contains("files-folder: signing-file-workers", signing);
        Assert.Contains("files-folder-depth: 1", signing);
        Assert.Contains(@"-Path ""signing-file-workers\$rid-$binary"" -Target ""signed-file-workers\$rid\$binary""", signing);
        foreach (var job in new[] { "build-x64", "build-arm64", "build-msix" })
        {
            var start = workflow.IndexOf($"  {job}:", StringComparison.Ordinal);
            var next = System.Text.RegularExpressions.Regex.Match(workflow[(start + 1)..], @"(?m)^  [a-z][a-z0-9-]+:");
            var block = workflow[start..(start + 1 + next.Index)];
            Assert.Contains("RequireSignedFileWorker:", block);
            var rid = job switch
            {
                "build-x64" => "win-x64",
                "build-arm64" => "win-arm64",
                _ => "win-${{ matrix.architecture }}",
            };
            Assert.Contains("path: ${{ runner.temp }}\\signed-file-workers", block);
            Assert.Contains($"\"OpenClawSignedFileWorkerPath=$env:RUNNER_TEMP\\signed-file-workers\\{rid}\" >> $env:GITHUB_ENV", block);
            Assert.DoesNotContain("OpenClawSignedFileWorkerPath:", block);
            Assert.True(block.IndexOf("name: Download signed fixed workers", StringComparison.Ordinal) <
                block.IndexOf("name: Bind signed fixed worker path", StringComparison.Ordinal));
            Assert.Contains("name: openclaw-signed-file-workers", block);
        }
        Assert.Contains("Condition=\"'$(OpenClawSignedFileWorkerPath)' == ''\"", targets);
        Assert.Contains("'$(RequireSignedFileWorker)' == 'true' and '$(OpenClawSignedFileWorkerPath)' == ''", targets);
        Assert.Contains("-RequireSignedWorker", targets);
        var verifier = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseExecutableSignatures.ps1"));
        Assert.Contains(@"^Workers\\FileWorker\\win-(x64|arm64)\\[0-9a-f]{32}\\OpenClaw\.FileWorker\.(exe|dll)$", verifier);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ReleaseWorkflow_SignsOnlyOpenClawOwnedPayloadBinaries(string lineEnding)
    {
        var workflow = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), ".github", "workflows", "ci.yml"));

        workflow = workflow.ReplaceLineEndings(lineEnding);

        Assert.DoesNotContain("azure/trusted-signing-action", workflow);
        Assert.DoesNotContain("AZURE_CLIENT_SECRET", workflow);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(workflow,
            @"(?m)^    environment: \$\{\{ needs\.metadata\.outputs\.signingEnvironment \}\}\r?$").Count);
        Assert.Contains("id-token: write", workflow);
        Assert.Contains("uses: azure/artifact-signing-action@v2", workflow);
        Assert.Contains("endpoint: https://eus.codesigning.azure.net/", workflow);
        Assert.Contains("signing-account-name: openclaw", workflow);
        Assert.Contains("certificate-profile-name: openclaw", workflow);
        Assert.Contains("Stage x64 OpenClaw Binaries for Signing", workflow);
        Assert.Contains("OpenClaw.Tray.WinUI.exe", workflow);
        Assert.Contains("OpenClaw.Tray.WinUI.dll", workflow);
        Assert.Contains("OpenClaw.Chat.dll", workflow);
        Assert.Contains("OpenClaw.Connection.dll", workflow);
        Assert.Contains("OpenClaw.SetupEngine.UI.dll", workflow);
        Assert.Contains("OpenClaw.SetupEngine.dll", workflow);
        Assert.Contains("OpenClaw.Shared.dll", workflow);
        Assert.Contains("OpenClawTray.FunctionalUI.dll", workflow);
        Assert.Contains(@"New-Item -ItemType HardLink -Path ""signing-input-x64\$binary"" -Target ""artifacts\tray-win-x64\$binary""", workflow);
        Assert.DoesNotContain("signing-input-x64\\OpenClaw.SetupEngine.exe", workflow);
        Assert.DoesNotContain("signing-input-x64\\OpenClaw.SetupEngine.UI.exe", workflow);
        Assert.Contains("Sign x64 OpenClaw Binaries", workflow);
        Assert.Contains("files-folder: signing-input-x64", workflow);
        Assert.Contains("Stage ARM64 OpenClaw Binaries for Signing", workflow);
        Assert.Contains(@"New-Item -ItemType HardLink -Path ""signing-input-arm64\$binary"" -Target ""artifacts\tray-win-arm64\$binary""", workflow);
        Assert.DoesNotContain("signing-input-arm64\\OpenClaw.SetupEngine.exe", workflow);
        Assert.DoesNotContain("signing-input-arm64\\OpenClaw.SetupEngine.UI.exe", workflow);
        Assert.Contains("Sign ARM64 OpenClaw Binaries", workflow);
        Assert.Contains("files-folder: signing-input-arm64", workflow);
        Assert.Contains("files-folder-filter: exe,dll", workflow);
        Assert.DoesNotContain("files-folder-recurse: true", workflow);
    }

    [Fact]
    public void ReleaseWorkflow_VerifiesExecutableSigningPolicy()
    {
        var workflow = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), ".github", "workflows", "ci.yml"));
        var verifier = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "scripts", "Test-ReleaseExecutableSignatures.ps1"));

        Assert.Contains("Test-ReleaseExecutableSignatures.ps1 -PayloadPath artifacts/tray-win-x64 -RequireSignedOpenClaw", workflow);
        Assert.Contains("Test-ReleaseExecutableSignatures.ps1 -PayloadPath artifacts/tray-win-arm64 -RequireSignedOpenClaw", workflow);
        Assert.Contains(@"^OpenClaw\.Tray\.WinUI\.exe$", verifier);
        Assert.Contains(@"^OpenClaw\.Tray\.WinUI\.dll$", verifier);
        Assert.Contains(@"^OpenClaw\.Chat\.dll$", verifier);
        Assert.Contains(@"^OpenClaw\.Connection\.dll$", verifier);
        Assert.Contains(@"^OpenClaw\.SetupEngine\.UI\.dll$", verifier);
        Assert.Contains(@"^OpenClaw\.SetupEngine\.dll$", verifier);
        Assert.Contains(@"^OpenClaw\.Shared\.dll$", verifier);
        Assert.Contains(@"^OpenClawTray\.FunctionalUI\.dll$", verifier);
        Assert.DoesNotContain(@"^SetupEngine\\OpenClaw\.SetupEngine\.exe$", verifier);
        Assert.DoesNotContain(@"^SetupEngine\\OpenClaw\.SetupEngine\.UI\.exe$", verifier);
        Assert.Contains("SetupEngine\\OpenClaw.SetupEngine.exe should not be present", verifier);
        Assert.Contains("SetupEngine\\OpenClaw.SetupEngine.UI.exe should not be present", verifier);
        Assert.Contains(@"(^|\\)createdump\.exe$", verifier);
        Assert.Contains(@"(^|\\)RestartAgent\.exe$", verifier);
        Assert.Contains(@"^(plm|wxc-wslc-daemon)\.exe$", verifier);
        Assert.Contains("@(\"plm.exe\", \"wxc-wslc-daemon.exe\")", verifier);
        Assert.Contains("Unknown executable in release payload", verifier);
        Assert.Contains("Unknown OpenClaw binary in release payload", verifier);
        Assert.Contains("$OpenClawSignerSubject", verifier);
        Assert.Contains("[StringComparison]::OrdinalIgnoreCase", verifier);
        Assert.Contains("OpenClaw binary is not signed by the expected OpenClaw signer", verifier);
    }

    [Fact]
    public void ReleaseWorkflow_BundlesAndVerifiesNativeRuntimeDependencies()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var installer = File.ReadAllText(Path.Combine(root, "installer.iss"));
        var verifier = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseNativeDependencies.ps1"));
        var targets = File.ReadAllText(Path.Combine(root, "src", "Directory.Build.targets"));

        Assert.Contains("Test-ReleaseNativeDependencies.ps1 -PayloadPath publish -RequireAppLocalVCRuntime", workflow);
        Assert.Contains("Test-ReleaseNativeDependencies.ps1 -PayloadPath artifacts/tray-win-x64 -RequireAppLocalVCRuntime", workflow);
        Assert.Contains("Test-ReleaseNativeDependencies.ps1 -PayloadPath artifacts/tray-win-arm64 -RequireAppLocalVCRuntime -SkipNativeLoadProbe", workflow);
        Assert.Contains("https://aka.ms/vc14/vc_redist.x64.exe", workflow);
        Assert.Contains("https://aka.ms/vc14/vc_redist.arm64.exe", workflow);
        Assert.Contains("Get-AuthenticodeSignature -LiteralPath $redist.Path", workflow);
        Assert.Contains("O=Microsoft Corporation", workflow);
        Assert.Contains("-InstallerVCRedistPath vc_redist.x64.exe", workflow);
        Assert.Contains("publish-arm64 -RequireAppLocalVCRuntime -RequireInstallerVCRedist -InstallerVCRedistPath vc_redist.arm64.exe -SkipNativeLoadProbe", workflow);
        Assert.Contains(@"/DvcRedist=$env:GITHUB_WORKSPACE\vc_redist.x64.exe", workflow);
        Assert.Contains(@"/DvcRedist=$env:GITHUB_WORKSPACE\vc_redist.arm64.exe", workflow);
        Assert.DoesNotContain("copy vc_redist.x64.exe publish-x64", workflow);
        Assert.DoesNotContain("copy vc_redist.x64.exe publish-arm64", workflow);
        Assert.Contains("OpenClawTray-${{ needs.metadata.outputs.semVer }}-win-arm64.zip", workflow);
        Assert.Contains("AfterInstall: InstallVCRuntime", installer);
        Assert.Contains("Exec(", installer);
        Assert.Contains("ResultCode = 3010", installer);
        Assert.Contains("ShouldLaunchTray", installer);
        Assert.Contains("Skipping post-install tray launch", installer);
        Assert.DoesNotContain(@"Filename: ""{tmp}\vc_redist.exe""", installer);
        Assert.Contains("Get-AuthenticodeSignature -LiteralPath $File.FullName", verifier);
        Assert.Contains("Get-VCRuntimeFiles", verifier);
        Assert.Contains("vcruntime140.dll", verifier);
        Assert.DoesNotContain("libsodium.dll", verifier);
        Assert.Contains("OpenClawNativeDependencyProbe", verifier);
        Assert.Contains("Microsoft.ML.OnnxRuntime.dll", verifier);
        Assert.Contains("onnxruntime.dll", verifier);
        Assert.Contains("sherpa-onnx-c-api.dll", verifier);
        Assert.Contains("TTS native stack probe", verifier);
        Assert.Contains("SkipNativeLoadProbe", verifier);
        Assert.Contains("CopyOpenClawVCRuntimeToPublish", targets);
        Assert.Contains("ResolveOpenClawVCRuntimeFromVSInstall", targets);
        Assert.Contains("ResolveOpenClawVCRuntimeArm64FromVSInstall", targets);
        Assert.Contains("VCRuntimeMinVersion", verifier);
    }

    [Fact]
    public void ReleaseWorkflow_PublishesSignedDevMsixForEveryTag()
    {
        var workflow = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), ".github", "workflows", "ci.yml"));

        Assert.Contains("Dev-signed packages publish on tag releases. Unsigned Store packages stay workflow-only.", workflow);
        Assert.Contains("global-json-file: global.json", workflow);
        Assert.Contains(@".\scripts\Build-StoreMsix.ps1 -Architecture", workflow);
        Assert.Contains(@".\scripts\Export-DevMsixArtifact.ps1", workflow);
        Assert.Contains("name: openclaw-msix-store-unsigned-", workflow);
        Assert.Contains("name: openclaw-msix-dev-", workflow);
        Assert.Contains("MSIX_RESULT: ${{ needs.build-msix.result }}", workflow);
        Assert.Contains("MSIX_BUNDLE_RESULT: ${{ needs.build-msix-bundle.result }}", workflow);
        Assert.Contains(@".\scripts\Build-StoreMsixBundle.ps1", workflow);
        Assert.Contains("name: openclaw-msix-store-unsigned-bundle", workflow);
        Assert.Contains("needs: [change-classification, metadata, reserve-msix-version, prepare-release-assets, build-msix-bundle, ci-gate]", workflow);
        Assert.Contains("needs.prepare-release-assets.result == 'success'", workflow);
        Assert.Contains("needs.build-msix-bundle.result == 'success'", workflow);
        Assert.DoesNotContain("Download win-x64 MSIX artifact", workflow);
        Assert.DoesNotContain("Download win-arm64 MSIX artifact", workflow);
        Assert.DoesNotContain("Sign Release MSIX Packages", workflow);
        Assert.DoesNotContain("pattern: openclaw-msix-store-unsigned-*", workflow);
        Assert.Contains(@".\scripts\Stage-DevMsixReleaseAssets.ps1", workflow);
        Assert.Contains("name: Download x64 signed Dev MSIX release artifact", workflow);
        Assert.Contains("name: Download ARM64 signed Dev MSIX release artifact", workflow);
        Assert.Contains("name: Trust signed Dev MSIX certificates for validation", workflow);
        Assert.Contains(@"$storePath = 'Cert:\LocalMachine\TrustedPeople'", workflow);
        Assert.DoesNotContain(@"Cert:\CurrentUser\TrustedPeople", workflow);
        Assert.Contains("name: Stage signed Dev MSIX release assets", workflow);
        Assert.Contains("name: Remove trusted Dev MSIX certificates", workflow);
        Assert.Contains("Get-AuthenticodeSignature -LiteralPath $packagePath", File.ReadAllText(
            Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "scripts", "Stage-DevMsixReleaseAssets.ps1")));
        Assert.Contains("-ExpectedWorkflowRunId $env:GITHUB_RUN_ID", workflow);
        Assert.DoesNotContain("if: needs.metadata.outputs.isMsixAlpha == 'true'", workflow);
        var releaseStep = ExtractReleaseStep(workflow);
        Assert.Contains("${{ steps.msix_release.outputs.files }}", releaseStep);
        Assert.Contains("${{ steps.msix_release.outputs.notes }}", releaseStep);
        Assert.DoesNotContain("OpenClaw-x64.msix", releaseStep);
        Assert.DoesNotContain("OpenClaw-arm64.msix", releaseStep);
        Assert.DoesNotContain("OpenClaw.msixbundle", releaseStep);
    }

    [Fact]
    public void ReleaseWorkflow_PreparesSignedAssetsBeforeTheFullCiGate()
    {
        var workflow = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), ".github", "workflows", "ci.yml"));
        var preparationStart = workflow.IndexOf("  prepare-release-assets:", StringComparison.Ordinal);
        var releaseStart = workflow.IndexOf("  release:", StringComparison.Ordinal);

        Assert.True(preparationStart >= 0, "Could not find release preparation job.");
        Assert.True(releaseStart > preparationStart, "Release publication must follow asset preparation.");

        var preparationJob = workflow[preparationStart..releaseStart];
        var releaseJob = workflow[releaseStart..];
        Assert.Contains("needs: [change-classification, fast-validation, metadata, reserve-msix-version, proof-pool-contracts, core-tests, tray-tests, build-x64, build-arm64]", preparationJob);
        Assert.Contains("needs.fast-validation.result == 'success'", preparationJob);
        Assert.DoesNotContain("ci-gate", preparationJob);
        Assert.Contains("name: Sign Installers", preparationJob);
        Assert.Contains("name: Upload prepared release assets", preparationJob);
        Assert.Contains("name: openclaw-release-assets", preparationJob);

        Assert.Contains("needs: [change-classification, metadata, reserve-msix-version, prepare-release-assets, build-msix-bundle, ci-gate]", releaseJob);
        Assert.Contains("needs.prepare-release-assets.result == 'success'", releaseJob);
        Assert.Contains("name: Download prepared release assets", releaseJob);
        Assert.Contains("name: openclaw-release-assets", releaseJob);
        Assert.Contains("name: Create Release", releaseJob);
        Assert.DoesNotContain("name: Sign Installers", releaseJob);
    }

    private static string ExtractReleaseStep(string workflow)
    {
        var start = workflow.IndexOf("    - name: Create Release", StringComparison.Ordinal);
        Assert.True(start >= 0, "Could not find Create Release step.");
        var nextBoundary = System.Text.RegularExpressions.Regex.Match(
            workflow[(start + 1)..], @"(?m)^(?:    - |  [A-Za-z0-9_-]+:)");
        return nextBoundary.Success
            ? workflow[start..(start + 1 + nextBoundary.Index)]
            : workflow[start..];
    }

}
