using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using static OpenClaw.Shared.Tests.Inkling2TestHardware;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// The CUDA driver gate for the Inkling 2 Mini runtime, which is built against CUDA 13.5 and
/// needs the driver's major.minor version, while every other runtime keeps its major-only rule.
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
    public void Cuda134Driver_RejectsInklingWithAnUpdateTheDriverReason(
        RuntimeArchitecture architecture,
        bool spark,
        string modelId)
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(InklingHost(architecture, spark, cudaMinor: 4), modelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.DriverCudaVersionTooOld, result.FailureCode);
        Assert.Equal(LocalInferenceSelectionFailureCode.None, result.SelectionFailureCode);
        Assert.False(result.CanOffer);
        Assert.Equal(spark ? SparkId : DiscreteId, result.SelectedGpu?.StableId);
        LocalInferenceUnavailableReason reason = LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result);
        Assert.Equal(LocalInferenceUnavailableReasonKind.DriverCudaVersionTooOld, reason.Kind);
        Assert.Equal("13.5", reason.RequiredCudaVersion);
        Assert.Equal(LocalModelCatalog.Find(modelId)!.DisplayName, reason.ModelDisplayName);
    }

    [Theory]
    [MemberData(nameof(InklingOnEveryHost))]
    public void Cuda135Driver_QualifiesInkling(RuntimeArchitecture architecture, bool spark, string modelId)
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(InklingHost(architecture, spark, cudaMinor: 5), modelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.None, result.FailureCode);
        Assert.True(result.CanOffer);
        Assert.Equal(modelId, result.Plan?.Model.Id);
        Assert.Equal(
            architecture == RuntimeArchitecture.Arm64
                ? LlamaRuntimeCatalog.Inkling2Arm64RuntimeId
                : LlamaRuntimeCatalog.Inkling2X64RuntimeId,
            result.Plan?.Runtime.Id);
    }

    [Theory]
    [InlineData(13, 5)]
    [InlineData(13, 6)]
    [InlineData(13, 9)]
    [InlineData(14, 0)] // a newer major supports every 13.x runtime whatever its minor
    [InlineData(14, null)]
    public void NewEnoughDriver_QualifiesInkling(int cudaMajor, int? cudaMinor)
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(32 * GiB, cudaMinor, cudaMajor));

        foreach (string modelId in new[] { LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalModelCatalog.Inkling2MiniQ4KXlModelId })
        {
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware, modelId);
            Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    public void OlderCuda13Driver_RejectsInkling(int cudaMinor)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(32 * GiB, cudaMinor)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityFailureCode.DriverCudaVersionTooOld, result.FailureCode);
    }

    [Theory]
    [MemberData(nameof(InklingOnEveryHost))]
    public void UnreadMinorVersion_IsAMissingFactForInkling(RuntimeArchitecture architecture, bool spark, string modelId)
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(InklingHost(architecture, spark, cudaMinor: null), modelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(3)]
    [InlineData(null)]
    public void OtherRuntimes_KeepTheMajorOnlyRuleOnTheSameHardware(int? cudaMinor)
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(32 * GiB, cudaMinor));

        foreach (string modelId in new[]
                 {
                     LocalModelCatalog.Qwen38_27BModelId,
                     LocalModelCatalog.Qwen27BModelId,
                     LocalModelCatalog.Bonsai2ModelId,
                 })
        {
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware, modelId);
            Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
            Assert.False(result.Plan!.Runtime.RequiresDriverCudaMinorVersion);
        }

        Assert.Equal(
            LocalModelCatalog.Qwen38_27BModelId,
            LocalInferenceEligibility.Evaluate(hardware).Plan?.Model.Id);
    }

    [Fact]
    public void OtherRuntimes_OnASparkWithAnOldOrUnreadMinorStillQualify()
    {
        foreach (int? cudaMinor in new int?[] { 4, null })
        {
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
                Host(RuntimeArchitecture.Arm64, Spark(45, cudaMinor)));

            Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
            Assert.Equal(LocalModelCatalog.Qwen35B_Q4KSModelId, result.Plan?.Model.Id);
        }
    }

    [Fact]
    public void Cuda12Driver_IsACapabilityFailureNotADriverUpdate()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(32 * GiB, cudaMinor: 8, cudaMajor: 12)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.CudaCapabilityTooLow, result.FailureCode);
    }

    [Fact]
    public void TooLittleMemory_IsReportedBeforeAnOldDriver()
    {
        // A driver update is only worth asking for on a GPU that can hold the model.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(12 * GiB, cudaMinor: 4)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
        Assert.Equal(
            LocalInferenceUnavailableReasonKind.InsufficientGpuMemory,
            LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result).Kind);
    }

    [Fact]
    public void TooLittleMemory_IsReportedBeforeAnUnreadMinorVersion()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, Discrete(12 * GiB, cudaMinor: null)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
    }

    [Theory]
    [InlineData(13, 4, (int)DriverCudaSupport.MinorTooLow)]
    [InlineData(13, 5, (int)DriverCudaSupport.Supported)]
    [InlineData(13, 6, (int)DriverCudaSupport.Supported)]
    [InlineData(14, 0, (int)DriverCudaSupport.Supported)]
    [InlineData(12, 9, (int)DriverCudaSupport.MajorTooLow)]
    [InlineData(13, null, (int)DriverCudaSupport.MinorUnknown)]
    public void GetDriverCudaSupport_ComparesMajorThenMinorForTheInklingRuntime(
        int cudaMajor,
        int? cudaMinor,
        int expectedSupport)
    {
        // The enum is internal, so the data carries its numeric value.
        var expected = (DriverCudaSupport)expectedSupport;
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, LlamaRuntimeCatalog.Inkling2RuntimeFamily)!;
        GpuInfo gpu = Discrete(32 * GiB, cudaMinor, cudaMajor);

        Assert.Equal(expected, LocalInferenceQualificationPolicy.GetDriverCudaSupport(gpu, runtime));
        Assert.Equal(
            expected == DriverCudaSupport.Supported,
            LocalInferenceQualificationPolicy.HasRuntimePrerequisites(gpu, runtime));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(null)]
    public void GetDriverCudaSupport_IgnoresTheMinorForAMajorOnlyRuntime(int? cudaMinor)
    {
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64)!;
        GpuInfo gpu = Discrete(32 * GiB, cudaMinor);

        Assert.Equal(DriverCudaSupport.Supported, LocalInferenceQualificationPolicy.GetDriverCudaSupport(gpu, runtime));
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
        Assert.Equal(LlamaRuntimeCatalog.Inkling2X64RuntimeId, result.Plan?.Runtime.Id);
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
        Assert.Equal(LlamaRuntimeCatalog.Inkling2Arm64RuntimeId, result.Plan?.Runtime.Id);
    }

    [Fact]
    public void EvaluateInstalled_ADriverDowngradeStillReportsTheDriver()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.EvaluateInstalled(
            Host(RuntimeArchitecture.X64, Discrete(24 * GiB, cudaMinor: 4)),
            LocalModelCatalog.Inkling2MiniQ4KXlModelId);

        Assert.Equal(LocalInferenceEligibilityFailureCode.DriverCudaVersionTooOld, result.FailureCode);
    }

    private static HostHardwareInfo InklingHost(RuntimeArchitecture architecture, bool spark, int? cudaMinor) =>
        spark
            ? Host(architecture, Spark(30, cudaMinor))
            : Host(architecture, Discrete(32 * GiB, cudaMinor));
}
