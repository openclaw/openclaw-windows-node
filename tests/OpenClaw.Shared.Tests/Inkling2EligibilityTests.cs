using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using static OpenClaw.Shared.Tests.Inkling2TestHardware;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Eligibility for the Inkling 2 Mini runtime, which is built against CUDA 13.5 and runs under
/// CUDA minor version compatibility on any CUDA 13 driver, so it follows the same major-version
/// rule as every other runtime.
/// </summary>
public class Inkling2EligibilityTests
{
    public static TheoryData<RuntimeArchitecture, bool, string> InklingOnEveryHost => new()
    {
        { RuntimeArchitecture.X64, false, LocalModelCatalog.Inkling2MiniIq3XxsModelId },
        { RuntimeArchitecture.X64, false, LocalModelCatalog.Inkling2MiniQ4KXlModelId },
        { RuntimeArchitecture.Arm64, true, LocalModelCatalog.Inkling2MiniIq3XxsModelId },
        { RuntimeArchitecture.Arm64, true, LocalModelCatalog.Inkling2MiniQ4KXlModelId },
    };

    [Theory]
    [MemberData(nameof(InklingOnEveryHost))]
    public void Cuda13Driver_QualifiesInkling(RuntimeArchitecture architecture, bool spark, string modelId)
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(InklingHost(architecture, spark), modelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.None, result.FailureCode);
        Assert.True(result.CanOffer);
        Assert.Equal(modelId, result.Plan?.Model.Id);
        Assert.Equal(
            architecture == RuntimeArchitecture.Arm64
                ? LlamaRuntimeCatalog.Cuda135Arm64RuntimeId
                : LlamaRuntimeCatalog.Cuda135X64RuntimeId,
            result.Plan?.Runtime.Id);
    }

    [Theory]
    [InlineData(13, true)]
    [InlineData(14, true)]
    [InlineData(12, false)]
    public void InklingRuntime_NeedsOnlyTheCudaMajorVersion(int cudaMajor, bool expected)
    {
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, LlamaRuntimeCatalog.Cuda135RuntimeFamily)!;
        GpuInfo gpu = Discrete(32 * GiB, cudaMajor);

        Assert.Equal(expected, LocalInferenceQualificationPolicy.HasRuntimePrerequisites(gpu, runtime));
        Assert.Equal(
            LocalInferenceQualificationPolicy.HasRuntimePrerequisites(gpu, LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64)!),
            LocalInferenceQualificationPolicy.HasRuntimePrerequisites(gpu, runtime));
    }

    [Fact]
    public void Cuda12Driver_IsACapabilityFailure()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(32 * GiB, cudaMajor: 12)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.CudaCapabilityTooLow, result.FailureCode);
    }

    [Fact]
    public void TooLittleMemory_ReportsTheCapacityShortfall()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(12 * GiB)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
        Assert.Equal(
            LocalInferenceUnavailableReasonKind.InsufficientGpuMemory,
            LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result).Kind);
    }

    [Fact]
    public void EvaluateInstalled_ResolvesAnInstalledInklingReceipt()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(16 * GiB));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateInstalled(hardware, LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal("ctx-65536-q8_0", result.Plan?.Profile.Id);
        Assert.Equal(LlamaRuntimeCatalog.Cuda135X64RuntimeId, result.Plan?.Runtime.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Explicit, result.Plan?.ModelSelectionOrigin);
        Assert.Equal(0, result.RequiredDiskBytes);
    }

    [Fact]
    public void EvaluateInstalled_OnThe32GbSparkKeepsTheSkuProfileAndBinding()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateInstalled(hardware, LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal("ctx-131072-q8_0", result.Plan?.Profile.Id);
        Assert.Equal(SparkId, result.Plan?.BoundGpuStableId);
        Assert.Equal(LlamaRuntimeCatalog.Cuda135Arm64RuntimeId, result.Plan?.Runtime.Id);
    }

    private static HostHardwareInfo InklingHost(RuntimeArchitecture architecture, bool spark) =>
        spark
            ? Host(architecture, Spark(30))
            : Host(architecture, Discrete(32 * GiB));
}
