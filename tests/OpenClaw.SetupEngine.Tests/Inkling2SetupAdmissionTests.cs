using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.SetupEngine.Tests;

/// <summary>
/// Setup admission for Inkling 2 Mini: the hardware step picks NVIDIA's 16 GB recipe on a
/// 16 GiB discrete GPU (at the 64K fallback profile) and on the 32 GB RTX Spark (at the
/// recipe's 128K profile), and refuses it on a driver whose CUDA minor version predates
/// the CUDA 13.5 runtime it needs.
/// </summary>
public class Inkling2SetupAdmissionTests
{
    private const string SparkName = "NVIDIA RTX Spark N1X";

    [Fact]
    public async Task Preflight_Selects64KInklingByDefaultOnA16GiBDiscreteGpu()
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        var context = CreateContext(config, logger, temp);
        var hardware = new HostHardwareInfo(RuntimeArchitecture.X64, 64L << 30, 48L << 30,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX 5080", 16L << 30, 16L << 30,
                DriverVersion: "620.0", CudaMajorVersion: 13, StableId: "GPU-discrete", CudaMinorVersion: 5)], false);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal("inkling-2-mini-ud-iq3-xxs", plan.Model.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, plan.ModelSelectionOrigin);
        Assert.Equal("inkling2-b12957-cuda13.5-x64", plan.Runtime.Id);
        Assert.Equal("ctx-65536-q8_0", plan.Profile.Id);
        Assert.Equal("ctx-65536-q8_0", config.LocalAi.SelectedProfileId);
        Assert.Equal("GPU-discrete", context.LocalAiEligibility.SelectedGpu!.StableId);
    }

    [Theory]
    [InlineData(null, LocalInferenceModelSelectionOrigin.Default)]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalInferenceModelSelectionOrigin.Explicit)]
    public async Task Preflight_SelectsTheRecipeProfileOnThe32GbRtxSpark(
        string? selectedModelId, LocalInferenceModelSelectionOrigin expectedOrigin)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = selectedModelId;
        var context = CreateContext(config, logger, temp);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Spark32Gb(cudaMinorVersion: 5)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal("inkling-2-mini-ud-iq3-xxs", plan.Model.Id);
        Assert.Equal(expectedOrigin, plan.ModelSelectionOrigin);
        Assert.Equal("inkling2-b12957-cuda13.5-arm64", plan.Runtime.Id);
        Assert.Equal("ctx-131072-q8_0", plan.Profile.Id);
        // The SKU recipe is bound to the Spark that produced it.
        Assert.Equal("GPU-spark", plan.BoundGpuStableId);
        Assert.Equal("ctx-131072-q8_0", config.LocalAi.SelectedProfileId);
    }

    [Theory]
    [InlineData(4, nameof(LocalInferenceEligibilityFailureCode.DriverCudaVersionTooOld))]
    // An unread minor version is a missing fact, not proof of an old driver.
    [InlineData(null, nameof(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete))]
    public async Task Preflight_RejectsExplicitInklingWithoutACuda135Driver(int? cudaMinorVersion, string expectedFailure)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = LocalModelCatalog.Inkling2MiniIq3XxsModelId;
        var context = CreateContext(config, logger, temp);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Spark32Gb(cudaMinorVersion)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Contains("does not meet the Local AI requirements", result.Message, StringComparison.Ordinal);
        Assert.Contains($"({expectedFailure}, None)", result.Message, StringComparison.Ordinal);
        Assert.Equal(expectedFailure, context.LocalAiEligibility!.FailureCode.ToString());
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, config.LocalAi.SelectedModelId);
        Assert.False(Directory.Exists(new OpenClaw.Connection.LocalAi.LocalAiPaths(temp.Path).RootDirectory));
    }

    private static SetupContext CreateContext(SetupConfig config, SetupLogger logger, TempDirectory temp) =>
        new(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);

    /// <summary>The 32 GB RTX Spark SKU: about 30 GiB of CUDA-visible unified memory.</summary>
    private static HostHardwareInfo Spark32Gb(int? cudaMinorVersion) =>
        new(RuntimeArchitecture.Arm64, 32L << 30, 20L << 30,
            [new GpuInfo(GpuVendor.Nvidia, SparkName, 30L << 30, 28L << 30,
                CudaMajorVersion: 13, StableId: "GPU-spark", CudaMinorVersion: cudaMinorVersion)], false);

    private sealed class FixedProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }
}
