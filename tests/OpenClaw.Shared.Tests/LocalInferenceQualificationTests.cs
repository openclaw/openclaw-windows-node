using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.Shared.IO;
using OpenClaw.TestSupport;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

public class LocalInferenceQualificationTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const long MiB = 1024L * 1024;

    [Fact]
    public void CudaVisibleDevicesSelector_FormatsDriverUuidLikeNvml()
    {
        byte[] cudaUuid = Convert.FromHexString("CC66BCA6B5FFDD70995CD81A07ADD980");

        Assert.Equal(
            "GPU-cc66bca6-b5ff-dd70-995c-d81a07add980",
            NvcudaDriver.ToCudaVisibleDevicesSelector(cudaUuid));
    }

    [Fact]
    public void CudaProbe_LoadsNativeDriverOnlyFromSystem32()
    {
        MethodInfo[] imports = typeof(NvcudaDriver).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Where(method => method.GetCustomAttribute<DllImportAttribute>() is { } import &&
                import.Value.Contains("nvcuda", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(imports);
        Assert.All(imports, method =>
        {
            DefaultDllImportSearchPathsAttribute attribute = Assert.IsType<DefaultDllImportSearchPathsAttribute>(
                method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>());
            Assert.Equal(DllImportSearchPath.System32, attribute.Paths);
        });
    }

    [Fact]
    public void CudaProbe_MissingUuidKeepsDetectedNvidiaGpuAsIncompleteFacts()
    {
        var reader = new StubCudaDeviceReader { DeviceCount = 1, Uuid = null };

        HostHardwareInfo hardware = Probe(reader);

        GpuInfo gpu = Assert.Single(hardware.Gpus);
        Assert.Equal(GpuVendor.Nvidia, gpu.Vendor);
        Assert.Null(gpu.StableId);
        Assert.Equal(32 * GiB, gpu.GpuVisibleMemoryBytes);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
        Assert.Equal(LocalInferenceSelectionFailureCode.None, result.SelectionFailureCode);
    }

    [Fact]
    public void CudaProbe_FailingUuidEntryPointKeepsDetectedNvidiaGpuAsIncompleteFacts()
    {
        var reader = new StubCudaDeviceReader
        {
            DeviceCount = 1,
            UuidFailure = () => new EntryPointNotFoundException("cuDeviceGetUuid_v2"),
        };

        HostHardwareInfo hardware = Probe(reader);

        GpuInfo gpu = Assert.Single(hardware.Gpus);
        Assert.Equal(GpuVendor.Nvidia, gpu.Vendor);
        Assert.Null(gpu.StableId);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
        Assert.NotEqual(LocalInferenceSelectionFailureCode.NoNvidiaGpu, result.SelectionFailureCode);
    }

    [Fact]
    public void CudaProbe_KeepsHealthyGpuWhenAnotherDeviceFailsItsUuidLookup()
    {
        var reader = new StubCudaDeviceReader
        {
            DeviceCount = 2,
            UuidByDevice = device => device == 0 ? null : "GPU-healthy",
        };

        HostHardwareInfo hardware = Probe(reader);

        Assert.Equal(2, hardware.Gpus.Count);
        Assert.Null(hardware.Gpus[0].StableId);
        Assert.Equal("GPU-healthy", hardware.Gpus[1].StableId);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal("GPU-healthy", result.SelectedGpu?.StableId);
    }

    [Fact]
    public void CudaProbe_FailedDeviceCountKeepsRetryableNvidiaFactsInsteadOfNoGpu()
    {
        var reader = new StubCudaDeviceReader { DeviceCount = null };

        HostHardwareInfo hardware = Probe(reader);

        Assert.True(hardware.HasNvidiaGpu);
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
    }

    [Fact]
    public void CudaProbe_FailedDeviceHandleKeepsRetryableNvidiaFacts()
    {
        var reader = new StubCudaDeviceReader { DeviceCount = 1, DeviceHandle = null };

        HostHardwareInfo hardware = Probe(reader);

        GpuInfo gpu = Assert.Single(hardware.Gpus);
        Assert.Equal(GpuVendor.Nvidia, gpu.Vendor);
        Assert.Null(gpu.StableId);
        Assert.Equal(
            LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete,
            LocalInferenceEligibility.Evaluate(hardware).FailureCode);
    }

    [Fact]
    public void CudaProbe_MissingNameStillReportsTheDetectedNvidiaDevice()
    {
        var reader = new StubCudaDeviceReader { DeviceCount = 1, Name = null };

        GpuInfo gpu = Assert.Single(Probe(reader).Gpus);

        Assert.Equal(GpuVendor.Nvidia, gpu.Vendor);
        Assert.False(string.IsNullOrWhiteSpace(gpu.Name));
        Assert.Equal("GPU-stub", gpu.StableId);
    }

    [Fact]
    public void CudaProbe_AbsentDriverIsDefinitiveNoNvidiaGpu() =>
        AssertDefinitiveNoNvidiaGpu(CudaDriverAvailability.Absent);

    [Fact]
    public void CudaProbe_DriverReportingNoDeviceIsDefinitiveNoNvidiaGpu() =>
        AssertDefinitiveNoNvidiaGpu(CudaDriverAvailability.NoDevice);

    private static void AssertDefinitiveNoNvidiaGpu(CudaDriverAvailability availability)
    {
        var reader = new StubCudaDeviceReader { Availability = availability };

        HostHardwareInfo hardware = Probe(reader);

        Assert.False(hardware.HasNvidiaGpu);
        Assert.Equal(
            LocalInferenceSelectionFailureCode.NoNvidiaGpu,
            LocalInferenceEligibility.Evaluate(hardware).SelectionFailureCode);
    }

    [Fact]
    public void CudaProbe_DriverInitializationFailureStaysRetryableRatherThanNoGpu()
    {
        // A driver/runtime mismatch fails cuInit while NVIDIA hardware is still
        // present, so presence is unknown rather than disproven.
        var reader = new StubCudaDeviceReader { Availability = CudaDriverAvailability.Failed };

        HostHardwareInfo hardware = Probe(reader);

        Assert.True(hardware.HasNvidiaGpu);
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
        Assert.NotEqual(LocalInferenceSelectionFailureCode.NoNvidiaGpu, result.SelectionFailureCode);
    }

    [Fact]
    public void CudaProbe_ZeroReportedDevicesIsAlsoDefinitiveNoNvidiaGpu()
    {
        var reader = new StubCudaDeviceReader { DeviceCount = 0 };

        Assert.Equal(
            LocalInferenceSelectionFailureCode.NoNvidiaGpu,
            LocalInferenceEligibility.Evaluate(Probe(reader)).SelectionFailureCode);
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64)]
    [InlineData(RuntimeArchitecture.Arm64)]
    public void CudaProbe_Qualifies48GbRtxSparkWithoutCappingAtIts16GbCarveout(
        RuntimeArchitecture architecture)
    {
        var reader = new StubCudaDeviceReader
        {
            Name = "NVIDIA RTX Spark N1X",
            Memory = (46_114L * MiB, 46_332L * MiB),
        };
        HostHardwareInfo hardware = Probe(reader) with
        {
            CpuArchitecture = architecture,
            LocalAiDiskSpace = new(500 * GiB, 500 * GiB, true),
        };

        GpuInfo gpu = Assert.Single(hardware.Gpus);
        Assert.Equal(46_332L * MiB, gpu.GpuVisibleMemoryBytes);
        Assert.Equal(46_114L * MiB, gpu.FreeGpuVisibleMemoryBytes);
        Assert.Null(gpu.SharedGpuMemoryBytes);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(46_332L * MiB, result.DetectedTotalMemoryBytes);
        Assert.Equal(46_114L * MiB, result.AvailableFreeMemoryBytes);
    }

    [Theory]
    [InlineData(15_061L, 16_375L)]
    [InlineData(0L, 46_332L)]
    [InlineData(30_720L, 49_152L)]
    public void CudaProbe_UsesCudaTotalAndFreeMemoryWithoutOtherMemorySources(long freeMiB, long totalMiB)
    {
        var reader = new StubCudaDeviceReader { Memory = (freeMiB * MiB, totalMiB * MiB) };

        GpuInfo gpu = Assert.Single(Probe(reader).Gpus);

        Assert.Equal(totalMiB * MiB, gpu.GpuVisibleMemoryBytes);
        Assert.Equal(freeMiB * MiB, gpu.FreeGpuVisibleMemoryBytes);
        Assert.Null(gpu.SharedGpuMemoryBytes);
    }

    [Fact]
    public void CudaProbe_MissingCudaMemoryKeepsIdentifiedDeviceRetryable()
    {
        HostHardwareInfo hardware = Probe(new StubCudaDeviceReader { Memory = null });

        GpuInfo gpu = Assert.Single(hardware.Gpus);
        Assert.Equal("GPU-stub", gpu.StableId);
        Assert.Null(gpu.GpuVisibleMemoryBytes);
        Assert.Null(gpu.FreeGpuVisibleMemoryBytes);
        Assert.Equal(
            LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete,
            LocalInferenceEligibility.Evaluate(hardware).FailureCode);
    }

    [Fact]
    public void Evaluate_InconclusiveGpuIsNotHiddenByADefinitivelyUnsupportedGpu()
    {
        // The unreadable device could still be supported, so reporting the other
        // adapter's definitive verdict would disable recheck on this machine.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.X64,
            new GpuInfo(GpuVendor.Nvidia, "NVIDIA unreadable adapter", CudaMajorVersion: 13),
            Gpu("NVIDIA small adapter", "GPU-small", 4, 4));

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
    }

    [Fact]
    public void Evaluate_EligibleGpuStillWinsOverAnInconclusiveGpu()
    {
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.X64,
            new GpuInfo(GpuVendor.Nvidia, "NVIDIA unreadable adapter", CudaMajorVersion: 13),
            Gpu("NVIDIA capable adapter", "GPU-capable", 48, 48));

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal("GPU-capable", result.SelectedGpu?.StableId);
    }

    private static HostHardwareInfo Probe(ICudaDeviceReader reader) =>
        new CudaHostHardwareProbe(reader).Probe();

    private sealed class StubCudaDeviceReader : ICudaDeviceReader
    {
        public CudaDriverAvailability Availability { get; init; } = CudaDriverAvailability.Ready;
        public int? DeviceCount { get; init; } = 1;
        public int? DeviceHandle { get; init; } = 0;
        public string? Name { get; init; } = "NVIDIA GeForce RTX 5090";
        public string? Uuid { get; init; } = "GPU-stub";
        public (long FreeBytes, long TotalBytes)? Memory { get; init; } = (32 * GiB, 32 * GiB);
        public Func<int, string?>? UuidByDevice { get; init; }
        public Func<Exception>? UuidFailure { get; init; }

        public CudaDriverAvailability TryInitialize() => Availability;

        public int? TryReadDeviceCount() => DeviceCount;

        public int? TryReadCudaMajorVersion() => 13;

        public int? TryReadDeviceHandle(int ordinal) => DeviceHandle is null ? null : ordinal;

        public string? TryReadDeviceName(int device) => Name;

        public string? TryReadDeviceUuid(int device) =>
            UuidFailure is not null
                ? throw UuidFailure()
                : UuidByDevice is not null ? UuidByDevice(device) : Uuid;

        public (long FreeBytes, long TotalBytes)? TryReadMemoryInfo(int device) => Memory;
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64, "NVIDIA GeForce RTX 5080", LlamaRuntimeCatalog.X64RuntimeId)]
    [InlineData(RuntimeArchitecture.Arm64, "NVIDIA GeForce RTX 5090", LlamaRuntimeCatalog.Arm64RuntimeId)]
    public void Evaluate_RoutesRuntimeByArchitectureWithoutGpuSkuPairing(
        RuntimeArchitecture architecture,
        string gpuName,
        string expectedRuntimeId)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(architecture, Gpu(gpuName, "GPU-generic", totalGiB: 32, freeGiB: 32)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(expectedRuntimeId, result.Plan?.Runtime.Id);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal(LocalModelCatalog.IntermediateContextTokens, result.Plan?.Profile.ContextTokens);
        Assert.Equal(KvCachePrecision.F16, result.Plan?.Profile.KeyCachePrecision);
    }

    // Boundaries verified against real hardware: a real 48GB-SKU RTX Spark
    // reads ~45.25 GiB (48,585,498,624 bytes) via cuMemGetInfo, matching the
    // "Gb48" case below almost exactly.
    [Theory]
    [InlineData(14, null)] // too little for even the 65K Inkling profile: no local AI recommended
    [InlineData(15, LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0")] // small carveout: 65K fallback
    [InlineData(20, LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-131072-q8_0")] // 32GB SKU, 12 GiB carveout (reads 22.19e9)
    [InlineData(30, LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-131072-q8_0")] // 32GB SKU -> Inkling 2 Mini (UD-IQ3_XXS)
    [InlineData(45, LocalModelCatalog.Qwen4_35BModelId, "ctx-262144-f16")] // 48GB SKU: 763,904 needs 47.27 GiB
    [InlineData(62, LocalModelCatalog.Qwen4_35BModelId, "ctx-763904-f16")] // 64GB SKU -> NVIDIA's RTX Spark recipe
    [InlineData(120, LocalModelCatalog.Qwen4_35BModelId, "ctx-763904-f16")] // 128GB SKU
    public void Evaluate_RoutesRtxSparkByFixedSkuTable(long totalGiB, string? expectedModelId, string? expectedProfileId = null)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB, totalGiB)));

        if (expectedModelId is null)
        {
            Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
            Assert.Equal(LocalInferenceEligibilityFailureCode.CatalogSelectionFailed, result.FailureCode);
            Assert.Equal(LocalInferenceSelectionFailureCode.NotRecommendedForSku, result.SelectionFailureCode);
            Assert.Null(result.Plan);
        }
        else
        {
            Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
            Assert.Equal(expectedModelId, result.Plan?.Model.Id);
            if (expectedProfileId is not null)
                Assert.Equal(expectedProfileId, result.Plan?.Profile.Id);
        }
    }

    // Each SKU's recommendation before Qwen4. Installs of those models recorded these
    // profiles, so repair and upgrade must reproduce them rather than re-fit the model.
    [Theory]
    [InlineData(45, LocalModelCatalog.Qwen35B_Q4KSModelId, "ctx-98304-f16")]
    [InlineData(62, LocalModelCatalog.Qwen38_27BModelId, "ctx-131072-q8_0")]
    [InlineData(120, LocalModelCatalog.Qwen38_27B_DFlashModelId, "ctx-262144-f16")]
    public void Evaluate_KeepsFormerSparkRecipeForItsModel(long totalGiB, string modelId, string profileId)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(
                RuntimeArchitecture.Arm64,
                Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB, totalGiB),
                Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 80, freeGiB: 80)),
            modelId);

        Assert.Equal(modelId, result.Plan?.Model.Id);
        Assert.Equal(profileId, result.Plan?.Profile.Id);
        Assert.Equal("GPU-spark", result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void Evaluate_GpuWithoutDiskForQwen4FallsBackToTheNextModelThatFits()
    {
        HostHardwareInfo hardware =
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 32, freeGiB: 32));
        // A shared volume too small for either Qwen4 or Inkling 2 Mini (UD-Q4_K_XL), whose
        // single-file download is copied next to the runtime.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            hardware with { LocalAiDiskSpace = new(30 * GiB, 30 * GiB, true) });

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, result.Plan?.Model.Id);

        // Room for UD-Q4_K_XL on both destinations but not for Qwen4's download: the fresh
        // pick is UD-Q4_K_XL (it was Qwen3.8 27B before Inkling).
        long q4KXlBytes = LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniQ4KXlModelId)!.MinimumFreeDiskBytes;
        long qwen4Bytes = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!.MinimumFreeDiskBytes;
        Assert.Equal(LocalModelCatalog.Inkling2MiniQ4KXlModelId, LocalInferenceEligibility.Evaluate(
            hardware with { LocalAiDiskSpace = new(q4KXlBytes, qwen4Bytes - 1, false) }).Plan?.Model.Id);
    }

    // Qwen4's compatibility copy is only its 11 MB metadata split, so a shared volume
    // needs the cache floor plus room for the runtime, not twice the cache floor.
    [Theory]
    [InlineData(40, 40, true)]
    [InlineData(3, 35, false)]
    public void Evaluate_GpuWithRoomForQwen4DownloadSelectsQwen4(long runtimeFreeGiB, long cacheFreeGiB, bool sharesVolume)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 32, freeGiB: 32)) with
            { LocalAiDiskSpace = new(runtimeFreeGiB * GiB, cacheFreeGiB * GiB, sharesVolume) });

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
    }

    [Theory]
    [InlineData(35, 35, true)]
    [InlineData(1, 40, false)]
    [InlineData(40, 33, false)]
    public void Evaluate_GpuWithoutRoomOnEitherDestinationFallsBackFromQwen4(long runtimeFreeGiB, long cacheFreeGiB, bool sharesVolume)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 32, freeGiB: 32)) with
            { LocalAiDiskSpace = new(runtimeFreeGiB * GiB, cacheFreeGiB * GiB, sharesVolume) });

        Assert.NotEqual(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
    }

    // Qwen4 is the Spark default, but a Spark that cannot hold its download must keep
    // its former pick rather than lose Local AI.
    [Theory]
    [InlineData(33, true)]
    public void Evaluate_SparkWithoutDiskForQwen4KeepsFormerPick(long freeGiB, bool hasReading)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB: 62, freeGiB: 62)) with
            { LocalAiDiskSpace = hasReading ? new(freeGiB * GiB, freeGiB * GiB, true) : null });

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, result.Plan?.Model.Id);
        Assert.Equal("ctx-131072-q8_0", result.Plan?.Profile.Id);
        Assert.Equal("GPU-spark", result.Plan?.BoundGpuStableId);
    }

    // The former pick is only a fallback if it fits. With room for neither model, the
    // Spark keeps Qwen4 and reports the disk shortfall so setup can offer a recheck.
    [Fact]
    public void Evaluate_SparkWithoutDiskForEitherModelReportsInsufficientDiskForQwen4()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB: 62, freeGiB: 62)) with
            { LocalAiDiskSpace = new(20 * GiB, 20 * GiB, true) });

        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace, result.FailureCode);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal("GPU-spark", result.Plan?.BoundGpuStableId);
    }

    // With separate volumes, the message must name the volume that is short and its own
    // requirement, not ask for the cache's 34 GiB on a runtime volume that needs about 2 GiB.
    [Theory]
    [InlineData(1, 40, false, LocalAiDiskShortfall.RuntimeVolume, "LocalAi_Reason_InsufficientDiskSpace_Runtime")]
    [InlineData(40, 10, false, LocalAiDiskShortfall.ModelCacheVolume, "LocalAi_Reason_InsufficientDiskSpace_ModelCache")]
    [InlineData(1, 10, false, LocalAiDiskShortfall.BothVolumes, "LocalAi_Reason_InsufficientDiskSpace")]
    [InlineData(20, 20, true, LocalAiDiskShortfall.SharedVolume, "LocalAi_Reason_InsufficientDiskSpace")]
    public void Evaluate_SparkDiskShortfallNamesTheVolumeThatIsShort(
        long runtimeFreeGiB, long cacheFreeGiB, bool sharesVolume, LocalAiDiskShortfall shortfall, string resourceKey)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB: 62, freeGiB: 62)) with
            { LocalAiDiskSpace = new(runtimeFreeGiB * GiB, cacheFreeGiB * GiB, sharesVolume) });

        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace, result.FailureCode);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal(shortfall, result.DiskShortfall);
        LocalInferenceUnavailableReason reason = LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result);
        Assert.Equal(resourceKey, reason.InsufficientDiskSpaceResourceKey);

        const long runtimeFloor = 10_948_032 + 2 * GiB;
        (long required, long available) = shortfall switch
        {
            LocalAiDiskShortfall.RuntimeVolume => (runtimeFloor, runtimeFreeGiB * GiB),
            LocalAiDiskShortfall.ModelCacheVolume => (34 * GiB, cacheFreeGiB * GiB),
            LocalAiDiskShortfall.SharedVolume => (34 * GiB + runtimeFloor, runtimeFreeGiB * GiB),
            _ => (34 * GiB, Math.Min(runtimeFreeGiB, cacheFreeGiB) * GiB),
        };
        Assert.Equal(required, result.RequiredDiskBytes);
        Assert.Equal(available, result.AvailableDiskBytes);
        if (shortfall == LocalAiDiskShortfall.BothVolumes)
            Assert.Equal(new LocalAiDiskShortage(runtimeFloor, 34 * GiB), reason.DiskShortage);
    }

    // An unreadable disk is not a shortfall. Keeping Qwen4 reports the missing fact instead.
    [Fact]
    public void Evaluate_SparkWithUnreadableDiskReportsIncompleteFactsForQwen4()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB: 62, freeGiB: 62)) with
            { LocalAiDiskSpace = null });

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal("GPU-spark", result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void Evaluate_Rtx5090WithSparkSizedMemoryIgnoresSkuTable()
    {
        // A non-Spark GPU that happens to have Spark-sized memory must still
        // take the generic priority/fit-test path -- SKU routing is keyed
        // strictly off the RTX Spark name, not memory size.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 45, freeGiB: 45)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Null(result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void Evaluate_SparkRecipeIsBoundToTheSparkGpuOnMixedHosts()
    {
        // The SKU table answers "what should THIS Spark run", so the recipe and the
        // GPU that runs it must be the same adapter. A discrete GPU with more free
        // memory must not win the eligibility ranking and end up running a recipe
        // that was chosen for the Spark.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(
                RuntimeArchitecture.Arm64,
                Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB: 45, freeGiB: 45),
                Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 80, freeGiB: 80)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal("GPU-spark", result.SelectedGpu?.StableId);
        Assert.Equal("GPU-spark", result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void Evaluate_UnrecommendedSparkSkuStillQualifiesADiscreteGpuOnTheSameHost()
    {
        // A Spark below the smallest shipping SKU has no recommended model, but that is
        // a statement about the Spark, not about the host. An eligible discrete GPU beside
        // it must still qualify through the generic path instead of the whole host being rejected.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(
                RuntimeArchitecture.X64,
                Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", totalGiB: 12, freeGiB: 12),
                Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 32, freeGiB: 32)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
        Assert.Equal("GPU-5090", result.SelectedGpu?.StableId);
        Assert.Null(result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void Evaluate_UnrecommendedSparkSkuAloneStillReportsNotRecommended()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", 12, 12)));

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(
            LocalInferenceSelectionFailureCode.NotRecommendedForSku,
            result.SelectionFailureCode);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(45)]
    [InlineData(62)]
    [InlineData(120)]
    public void Evaluate_SparkRecommendationRoundTrippedBySetupKeepsItsSkuProfile(long totalGiB)
    {
        // Normal setup persists the recommended model id and passes it back as an
        // explicit request, so the recommendation must resolve identically both ways.
        // Otherwise the SKU's pinned profile (the 64 GB tier's reduced context is not
        // the largest that merely fits) is silently replaced by the generic fit-test.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64,
            Gpu("NVIDIA RTX Spark N1X", "GPU-spark", totalGiB, totalGiB));

        LocalInferenceEligibilityResult recommended = LocalInferenceEligibility.Evaluate(hardware);
        LocalInferenceEligibilityResult roundTripped = LocalInferenceEligibility.Evaluate(
            hardware,
            recommended.Plan!.Model.Id);

        Assert.Equal(recommended.Plan!.Model.Id, roundTripped.Plan?.Model.Id);
        Assert.Equal(recommended.Plan!.Profile.Id, roundTripped.Plan?.Profile.Id);
        Assert.Equal("GPU-spark", roundTripped.Plan?.BoundGpuStableId);
        Assert.Equal(recommended.SelectedGpu?.StableId, roundTripped.SelectedGpu?.StableId);
    }

    [Fact]
    public void Evaluate_ExplicitNonRecommendedModelOnSparkStillUsesTheGenericFitTest()
    {
        // A real user override must not be forced onto the SKU recipe.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64,
            Gpu("NVIDIA RTX Spark N1X", "GPU-spark", 62, 62));

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            hardware,
            LocalModelCatalog.Qwen27BModelId);

        Assert.Equal(LocalModelCatalog.Qwen27BModelId, result.Plan?.Model.Id);
        Assert.Null(result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_KeepsAValidSavedModelOnASparkWithNoSkuRecommendation()
    {
        // A Spark below the 32 GB SKU has no recommended default, but it still runs a model
        // that was already configured. Rerunning setup must not switch Local AI off there.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.X64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", 12, 12));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(
                hardware,
                LocalModelCatalog.Bonsai2ModelId);

        Assert.Equal(
            LocalInferenceSelectionFailureCode.NotRecommendedForSku,
            LocalInferenceEligibility.Evaluate(hardware).SelectionFailureCode);
        Assert.True(result.CanInstall);
        Assert.Equal(LocalModelCatalog.Bonsai2ModelId, result.Plan?.Model.Id);
        Assert.NotNull(result.SelectedGpu);
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_PreservesTheRecoveryPinnedModelAndProfileOnASparkWithNoSkuRecommendation()
    {
        // Recovery pins the configured model and reuses its resolved plan. On a SKU with no
        // recommended default that selection must survive the availability gate with the same
        // model and the same profile the explicit path resolves, so a recovery rerun does not
        // silently move an existing install to a different context or KV precision.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.X64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", 12, 12));
        const string pinnedModelId = LocalModelCatalog.Bonsai2ModelId;

        LocalInferenceEligibilityResult availability =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(hardware, pinnedModelId);
        LocalInferenceEligibilityResult pinned =
            LocalInferenceEligibility.Evaluate(hardware, pinnedModelId);

        Assert.True(availability.CanInstall);
        Assert.Equal(pinnedModelId, availability.Plan?.Model.Id);
        Assert.Equal(pinned.Plan?.Profile.Id, availability.Plan?.Profile.Id);
        Assert.Equal(pinned.Plan?.Profile.ContextTokens, availability.Plan?.Profile.ContextTokens);
        Assert.Equal(pinned.Plan?.Profile.KeyCachePrecision, availability.Plan?.Profile.KeyCachePrecision);
        Assert.Equal(pinned.SelectedGpu?.StableId, availability.SelectedGpu?.StableId);
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_WithNoSavedModelStillReportsNotRecommended()
    {
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", 12, 12));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(hardware, configuredModelId: null);

        Assert.False(result.CanInstall);
        Assert.Equal(
            LocalInferenceSelectionFailureCode.NotRecommendedForSku,
            result.SelectionFailureCode);
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_UnknownSavedModelReportsThatModelsFailure()
    {
        // The reason must name what is wrong with the saved selection, not fall back to the
        // SKU's generic no-recommendation message, or setup offers no path to recovery.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark12", 12, 12));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(hardware, "no-such-model-id");

        Assert.False(result.CanInstall);
        Assert.Equal(LocalInferenceSelectionFailureCode.UnknownModel, result.SelectionFailureCode);
        Assert.Equal(
            LocalInferenceUnavailableReasonKind.UnknownModel,
            LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result).Kind);
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_OversizedSavedModelReportsCapacityNotSkuPolicy()
    {
        // A saved model that no longer fits must report the capacity shortfall, including the
        // model name and the required and detected memory the setup page renders.
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-sparkSmall", 12, 12));

        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(
                hardware,
                LocalModelCatalog.Qwen38_27BModelId);

        Assert.False(result.CanInstall);
        Assert.Equal(
            LocalInferenceEligibilityFailureCode.InsufficientGpuMemory,
            result.FailureCode);
        LocalInferenceUnavailableReason reason =
            LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result);
        Assert.Equal(LocalInferenceUnavailableReasonKind.InsufficientGpuMemory, reason.Kind);
        Assert.False(string.IsNullOrWhiteSpace(reason.ModelDisplayName));
    }

    [Fact]
    public void EvaluateForConfiguredAvailability_LeavesNonSparkDevicesUnchanged()
    {
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", 32, 32));

        LocalInferenceEligibilityResult withSaved =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(
                hardware, LocalModelCatalog.Qwen27BModelId);
        LocalInferenceEligibilityResult device = LocalInferenceEligibility.Evaluate(hardware);

        Assert.True(withSaved.CanInstall);
        Assert.Equal(device.Plan?.Model.Id, withSaved.Plan?.Model.Id);
    }

    [Fact]
    public void Evaluate_HugeNonSparkGpuStillDefaultsToTheRecommendedModel()
    {
        // A priority-0, IsExplicitAlternative model must never win the generic
        // default/fallback pick regardless of available memory. The guard in
        // SelectDefaultModelAndProfile keeps that true as the catalog grows. An x64 GPU
        // this large gets the unsloth Qwen4 recipe.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA arbitrary huge adapter", "GPU-huge", totalGiB: 200, freeGiB: 200)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35B_UnslothModelId, result.Plan?.Model.Id);
        Assert.DoesNotContain(
            LocalModelCatalog.Models,
            m => m.RecommendationPriority == 0 && m.IsExplicitAlternative && m.Id == result.Plan!.Model.Id);
    }

    [Fact]
    public void Evaluate_UnsetModelChoosesHighestPriorityModelThatFitsTotalCapacity()
    {
        // The first two are RTX 5090 readings: Windows keeps about 1.7 GB of an idle
        // card out of CUDA's free memory.
        var cases = new[]
        {
            (TotalBytes: 34_190_458_880L, FreeBytes: 32_432_455_680L,
                ModelId: LocalModelCatalog.Qwen4_35BModelId,
                ContextTokens: LocalModelCatalog.IntermediateContextTokens,
                Precision: KvCachePrecision.F16,
                RequiredBytes: 31_803_115_616L),
            (TotalBytes: 34_162_016_256L, FreeBytes: 32_499_564_544L,
                ModelId: LocalModelCatalog.Qwen4_35BModelId,
                ContextTokens: LocalModelCatalog.IntermediateContextTokens,
                Precision: KvCachePrecision.F16,
                RequiredBytes: 31_803_115_616L),
            (TotalBytes: 24 * GiB, FreeBytes: 24 * GiB,
                ModelId: LocalModelCatalog.Inkling2MiniQ4KXlModelId,
                ContextTokens: LocalModelCatalog.ReducedContextTokens,
                Precision: KvCachePrecision.Q8_0,
                RequiredBytes: 23_774_493_344L),
        };
        foreach (var testCase in cases)
        {
            GpuInfo gpu = Gpu("NVIDIA arbitrary adapter", "GPU-capacity", 1, 1) with
            {
                GpuVisibleMemoryBytes = testCase.TotalBytes,
                FreeGpuVisibleMemoryBytes = testCase.FreeBytes,
            };
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
                Hardware(RuntimeArchitecture.X64, gpu));

            Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
            Assert.Equal(testCase.ModelId, result.Plan?.Model.Id);
            Assert.Equal(testCase.ContextTokens, result.Plan?.Profile.ContextTokens);
            Assert.Equal(testCase.Precision, result.Plan?.Profile.KeyCachePrecision);
            Assert.Equal(testCase.RequiredBytes, result.RequiredTotalMemoryBytes);
            Assert.True(result.Plan?.Profile.ContextTokens >= LocalModelCatalog.MinimumContextTokens);
            Assert.Equal(LocalInferenceModelSelectionOrigin.Default, result.Plan?.ModelSelectionOrigin);
        }
    }

    [Fact]
    public void Evaluate_UnsetModelSelectsLowMemoryProfileFor16GiBCapacity()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA arbitrary adapter", "GPU-16", 16, 16)) with
            { LocalAiDiskSpace = new(20 * GiB, 20 * GiB, true) });

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.None, result.FailureCode);
        Assert.Equal(LocalModelCatalog.Bonsai2ModelId, result.Plan?.Model.Id);
        Assert.DoesNotContain(LocalModelCatalog.Models, model => model.Id == "qwen3.5-9b-mtp-q4-k-m");
    }

    // Cards that hold neither Qwen4 nor Inkling 2 Mini (UD-Q4_K_XL) default to NVIDIA's 16 GB
    // recipe: at its 65,536-token fallback on 16 GiB and at the recipe's 131,072 on 20 GiB.
    [Theory]
    [InlineData(16, "ctx-65536-q8_0")]
    [InlineData(20, "ctx-131072-q8_0")]
    public void Evaluate_UnsetModelPicksInkling2MiniIq3XxsOn16And20GiBCards(long totalGiB, string profileId)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA arbitrary adapter", "GPU-inkling", totalGiB, totalGiB)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal(profileId, result.Plan?.Profile.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, result.Plan?.ModelSelectionOrigin);
        Assert.Equal(LocalModelReasoningProfile.Qwen38, result.Plan?.Model.ReasoningProfile);
        Assert.True(result.Plan?.Model.SupportsVision);
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64, LocalModelCatalog.Inkling2MiniIq3XxsModelId, 13, 12, 24)]
    [InlineData(RuntimeArchitecture.Arm64, LocalModelCatalog.Inkling2MiniIq3XxsModelId, 12, 12, 24)]
    [InlineData(RuntimeArchitecture.X64, LocalModelCatalog.Inkling2MiniQ4KXlModelId, 18, 18, 36)]
    public void Evaluate_Inkling2MiniFreshInstallNeedsItsDiskFloorOnEachDestination(
        RuntimeArchitecture architecture, string modelId, long runtimeGiB, long cacheGiB, long sharedGiB)
    {
        HostHardwareInfo hardware =
            Hardware(architecture, Gpu("NVIDIA GeForce RTX 5090", "GPU-5090", totalGiB: 32, freeGiB: 32));
        LocalInferenceEligibilityResult FreshInstall(long runtime, long cache, bool shared = false) =>
            LocalInferenceEligibility.Evaluate(
                hardware with { LocalAiDiskSpace = new(runtime, cache, shared) }, modelId);

        var admitted = FreshInstall(runtimeGiB * GiB, cacheGiB * GiB);
        Assert.True(admitted.CanInstall);
        // A runtime update must still fit at the advertised floor. RequiredFiles is a lower
        // bound: setup also extracts the archive's optional tools and stages the VC++ DLLs.
        var plan = admitted.Plan!;
        long runtimePayload = plan.Runtime.TotalDownloadSizeBytes +
            plan.Runtime.RequiredFiles.Sum(file => file.SizeBytes) + plan.Model.Weights.SizeBytes;
        Assert.True(runtimePayload <= runtimeGiB * GiB);

        var shortRuntime = FreshInstall(runtimeGiB * GiB - 1, cacheGiB * GiB);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace, shortRuntime.FailureCode);
        Assert.Equal(runtimeGiB * GiB, shortRuntime.RequiredDiskBytes);
        var shortCache = FreshInstall(runtimeGiB * GiB, cacheGiB * GiB - 1);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace, shortCache.FailureCode);
        Assert.Equal(LocalAiDiskShortfall.ModelCacheVolume, shortCache.DiskShortfall);
        Assert.Equal(cacheGiB * GiB, shortCache.RequiredDiskBytes);
        Assert.Equal(cacheGiB * GiB - 1, shortCache.AvailableDiskBytes);
        long shared = sharedGiB * GiB;
        Assert.True(FreshInstall(shared, shared, shared: true).CanInstall);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace,
            FreshInstall(shared - 1, shared - 1, shared: true).FailureCode);
        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, LocalInferenceEligibility.EvaluateInstalled(
            hardware with { LocalAiDiskSpace = new(GiB, GiB, true) }, modelId).Status);
    }

    [Fact]
    public void DiskProbe_UsesTheNearestExistingDirectoriesAndCombinesMountAliases()
    {
        using var temp = new TempDirectory();
        string mount = Directory.CreateDirectory(temp.Combine("mounted")).FullName;
        string alias = Directory.CreateDirectory(temp.Combine("alias")).FullName;
        string runtime = Path.Combine(mount, "missing", "runtime");
        string cache = temp.Combine("missing", "hub");
        const string mounted = @"\\?\Volume{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}\models";
        const string parent = @"\\?\Volume{bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb}\data";
        string Resolve(string directory) => directory == mount || directory == alias ? mounted : parent;
        static long Free(string path) => path == mounted ? 13 * GiB : 100 * GiB;

        var split = LocalAiDiskSpaceProbe.ReadDestinations(runtime, cache, Resolve, Free);
        Assert.Equal(new LocalAiDiskSpaceInfo(13 * GiB, 100 * GiB, false), split);
        var reversed = LocalAiDiskSpaceProbe.ReadDestinations(cache, runtime, Resolve, Free);
        Assert.Equal(new LocalAiDiskSpaceInfo(100 * GiB, 13 * GiB, false), reversed);
        var shared = LocalAiDiskSpaceProbe.ReadDestinations(runtime, Path.Combine(alias, "hub"), Resolve, Free);
        Assert.Equal(new LocalAiDiskSpaceInfo(13 * GiB, 13 * GiB, true), shared);
        Assert.False(Directory.Exists(runtime));
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public void DiskProbe_VolumeGuidAndDrivePathShareOneBudgetWithoutCreatingDirectories()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDirectory();
        string volumePath = WindowsExistingPathResolver.ResolveVolumePath(temp.Path);
        Assert.StartsWith(@"\\?\Volume{", volumePath, StringComparison.OrdinalIgnoreCase);
        var disk = LocalAiDiskSpaceProbe.ReadDestinations(
            temp.Combine("missing", "runtime"), Path.Combine(volumePath, "cache", "hub"));

        Assert.True(disk.SharesVolume);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Theory]
    [InlineData(3, @"\\?\UNC\storage\models\hub")] // ERROR_PATH_NOT_FOUND on SMB
    [InlineData(50, @"\\?\Z:\models\hub")] // ERROR_NOT_SUPPORTED
    public void DiskProbe_CacheWithoutVolumeGuidUsesTheFinalDirectory(int error, string finalPath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDirectory();
        string runtime = Directory.CreateDirectory(temp.Combine("runtime")).FullName;
        const string local = @"\\?\Volume{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}\runtime";
        Microsoft.Win32.SafeHandles.SafeFileHandle? original = null;
        string Resolve(string directory) => directory == runtime ? local :
            WindowsExistingPathResolver.ResolveVolumePath(directory, (handle, buffer, _, flags) =>
            {
                if (flags == 0)
                {
                    Assert.Same(original, handle);
                    return (uint)buffer.Append(finalPath).Length;
                }
                original = handle;
                Marshal.SetLastPInvokeError(error);
                return 0;
            });
        long Free(string path) => path switch
        {
            local => 100 * GiB,
            _ when path == finalPath => 24 * GiB,
            _ => throw new IOException("Expected the resolved directory, not a drive root."),
        };
        var disk = LocalAiDiskSpaceProbe.ReadDestinations(runtime, temp.Combine("missing", "cache"), Resolve, Free);
        Assert.Equal(new LocalAiDiskSpaceInfo(100 * GiB, 24 * GiB, true), disk);
        Assert.True(disk.Fits(12 * GiB, 12 * GiB));
    }

    [Theory]
    [InlineData(@"\\?\UNC\storage\models\hub", @"\\?\UNC\STORAGE\models\runtime")]
    [InlineData(@"\\?\UNC\storage\models\hub", @"\\?\UNC\alias\share\runtime")]
    [InlineData(@"\\?\UNC\localhost\share\hub", @"\\?\Volume{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}\runtime")]
    [InlineData(@"\\?\Z:\hub", @"\\?\Y:\runtime")]
    public void DiskProbe_AmbiguousAliasesCannotSpendTheSameSpaceTwice(string cachePath, string runtimePath)
    {
        using var temp = new TempDirectory();
        string cache = Directory.CreateDirectory(temp.Combine("cache")).FullName;
        var disk = LocalAiDiskSpaceProbe.ReadDestinations(temp.Path, cache,
            path => path == cache ? cachePath : runtimePath, _ => 13 * GiB);
        Assert.True(disk.SharesVolume);
        Assert.False(disk.Fits(12 * GiB, 12 * GiB));
        var hardware = Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA RTX", "GPU-16", 16, 16)) with
        {
            LocalAiDiskSpace = disk,
        };
        var result = LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniIq3XxsModelId);
        Assert.Equal(new LocalAiDiskShortage(SharedBytes: 24 * GiB),
            LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result).DiskShortage);
    }

    [Fact]
    public void DiskProbe_DoesNotRetryDeniedVolumeQueriesAsDrivePaths()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDirectory();
        Assert.Throws<IOException>(() => WindowsExistingPathResolver.ResolveVolumePath(temp.Path, (_, buffer, _, flags) =>
        {
            if (flags == 0)
                return (uint)buffer.Append(@"\\?\Z:\hub").Length;
            Marshal.SetLastPInvokeError(5); // ERROR_ACCESS_DENIED
            return 0;
        }));
    }

    [Fact]
    public void Evaluate_SplitVolumesCannotUseSpareCacheSpaceForTheX64InklingRuntime()
    {
        var hardware = Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA RTX", "GPU-16", 16, 16)) with
        {
            LocalAiDiskSpace = new(12 * GiB, 100 * GiB, false),
        };
        const string modelId = LocalModelCatalog.Inkling2MiniIq3XxsModelId;

        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace,
            LocalInferenceEligibility.Evaluate(hardware, modelId).FailureCode);
        Assert.Equal(LocalModelCatalog.Bonsai2ModelId, LocalInferenceEligibility.Evaluate(hardware).Plan?.Model.Id);
        Assert.True(LocalInferenceEligibility.EvaluateInstalled(hardware, modelId).CanInstall);
    }

    // Pickers list every qualifying model but only one Inkling 2 Mini quantization: UD-IQ3_XXS
    // gives way where UD-Q4_K_XL is listed, and a 32 GB Spark alone (memory shared with Windows)
    // does not list UD-Q4_K_XL. The host's default and the configured model are always kept.
    [Theory]
    [InlineData(16, 0, null, null)]
    [InlineData(24, 0, null, LocalModelCatalog.Inkling2MiniIq3XxsModelId)]
    [InlineData(24, 0, LocalModelCatalog.Inkling2MiniIq3XxsModelId, null)]
    [InlineData(0, 21, null, LocalModelCatalog.Inkling2MiniQ4KXlModelId)]
    [InlineData(0, 30, null, LocalModelCatalog.Inkling2MiniQ4KXlModelId)]
    [InlineData(0, 30, LocalModelCatalog.Inkling2MiniQ4KXlModelId, null)]
    [InlineData(32, 30, null, null)]
    [InlineData(0, 45, null, LocalModelCatalog.Inkling2MiniIq3XxsModelId)]
    public void OfferedPlans_ListOneInklingQuantizationBesideEveryOtherQualifyingModel(
        long discreteGiB, long sparkGiB, string? configuredModelId, string? hiddenModelId)
    {
        var gpus = new List<GpuInfo>();
        if (sparkGiB > 0)
            gpus.Add(Gpu("NVIDIA RTX Spark N1X", "GPU-spark", sparkGiB, sparkGiB));
        if (discreteGiB > 0)
            gpus.Add(Gpu("NVIDIA GeForce RTX 5090", "GPU-discrete", discreteGiB, discreteGiB));
        HostHardwareInfo hardware = Hardware(
            sparkGiB > 0 ? RuntimeArchitecture.Arm64 : RuntimeArchitecture.X64, gpus.ToArray());
        string[] qualifying = LocalModelCatalog.Models
            .Where(model => LocalInferenceEligibility.Evaluate(hardware, model.Id) is { CanOffer: true, Plan: not null })
            .Select(model => model.Id)
            .ToArray();

        string[] offered = LocalInferenceEligibility
            .OfferedPlans(hardware, id => LocalInferenceEligibility.Evaluate(hardware, id), configuredModelId)
            .Select(plan => plan.Model.Id)
            .ToArray();

        if (hiddenModelId is not null)
            Assert.Contains(hiddenModelId, qualifying);
        // The 24 GB and 96 GB Qwen4 recipes have their own listing rules, covered separately.
        string[] ownRule = [LocalModelCatalog.Qwen4_35B_Iq4XsModelId, LocalModelCatalog.Qwen4_35B_UnslothModelId];
        Assert.Equal(
            qualifying.Where(id => id != hiddenModelId && !ownRule.Contains(id)),
            offered.Where(id => !ownRule.Contains(id)));
    }

    // Pickers list one Qwen4 quantization: UD-IQ4_XS where Q4_K_M does not qualify (24 GiB
    // cards), never on a 32 GB Spark alone, and always when it is the configured model.
    [Theory]
    [InlineData(24, 0, null, true)]
    [InlineData(32, 0, null, false)]
    [InlineData(96, 0, null, false)]
    [InlineData(32, 0, LocalModelCatalog.Qwen4_35B_Iq4XsModelId, true)]
    [InlineData(0, 30, null, false)]
    [InlineData(0, 45, null, false)]
    [InlineData(16, 0, null, false)]
    public void OfferedPlans_ListQwen4Iq4XsOnlyWhereQ4KMDoesNotQualify(
        long discreteGiB, long sparkGiB, string? configuredModelId, bool listed)
    {
        var gpus = new List<GpuInfo>();
        if (sparkGiB > 0)
            gpus.Add(Gpu("NVIDIA RTX Spark N1X", "GPU-spark", sparkGiB, sparkGiB));
        if (discreteGiB > 0)
            gpus.Add(Gpu("NVIDIA GeForce RTX 5090", "GPU-discrete", discreteGiB, discreteGiB));
        HostHardwareInfo hardware = Hardware(
            sparkGiB > 0 ? RuntimeArchitecture.Arm64 : RuntimeArchitecture.X64, gpus.ToArray());

        string[] offered = LocalInferenceEligibility
            .OfferedPlans(hardware, id => LocalInferenceEligibility.Evaluate(hardware, id), configuredModelId)
            .Select(plan => plan.Model.Id)
            .ToArray();

        Assert.Equal(listed, offered.Contains(LocalModelCatalog.Qwen4_35B_Iq4XsModelId));
    }

    // The option never displaces the 24 GiB default, and an explicit request for it qualifies.
    [Fact]
    public void Evaluate_Qwen4Iq4XsIsAnOptionOn24GiBCardsNotTheDefault()
    {
        HostHardwareInfo hardware =
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA GeForce RTX 4090", "GPU-4090", totalGiB: 24, freeGiB: 24));

        Assert.Equal(LocalModelCatalog.Inkling2MiniQ4KXlModelId,
            LocalInferenceEligibility.Evaluate(hardware).Plan?.Model.Id);
        LocalInferenceEligibilityResult requested =
            LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Qwen4_35B_Iq4XsModelId);
        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, requested.Status);
        Assert.Equal("ctx-93184-q8_0", requested.Plan?.Profile.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Explicit, requested.Plan?.ModelSelectionOrigin);
    }

    [Fact]
    public void Evaluate_Removed16GiBModelIdIsUnknown()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, Gpu("NVIDIA arbitrary adapter", "GPU-32", 32, 32)),
            "qwen3.5-9b-mtp-q4-k-m");

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.CatalogSelectionFailed, result.FailureCode);
        Assert.Equal(LocalInferenceSelectionFailureCode.UnknownModel, result.SelectionFailureCode);
        Assert.Null(result.Plan);
    }

    [Fact]
    public void Evaluate_ExplicitModelNeverDowngradesAndReportsExactCapacity()
    {
        var cases = new[]
        {
            (ModelId: LocalModelCatalog.Qwen38_27BModelId, TotalGiB: 32,
                Status: LocalInferenceEligibilityStatus.Eligible,
                ContextTokens: LocalModelCatalog.IntermediateContextTokens,
                Precision: KvCachePrecision.Q8_0, RequiredBytes: 31_253_556_128L),
            (ModelId: LocalModelCatalog.Qwen35BModelId, TotalGiB: 32,
                Status: LocalInferenceEligibilityStatus.Eligible,
                ContextTokens: LocalModelCatalog.IntermediateContextTokens,
                Precision: KvCachePrecision.Q8_0, RequiredBytes: 32_532_584_736L),
            (ModelId: LocalModelCatalog.Qwen27BModelId, TotalGiB: 32,
                Status: LocalInferenceEligibilityStatus.Eligible,
                ContextTokens: LocalModelCatalog.IntermediateContextTokens,
                Precision: KvCachePrecision.Q8_0, RequiredBytes: 31_895_889_024L),
            (ModelId: LocalModelCatalog.Qwen35BModelId, TotalGiB: 16,
                Status: LocalInferenceEligibilityStatus.Unsupported,
                ContextTokens: LocalModelCatalog.MinimumContextTokens,
                Precision: KvCachePrecision.Q8_0, RequiredBytes: 27_742_689_568L),
        };
        foreach (var testCase in cases)
        {
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
                Hardware(RuntimeArchitecture.X64, Gpu(
                    "NVIDIA arbitrary adapter", "GPU-explicit", testCase.TotalGiB, testCase.TotalGiB)),
                testCase.ModelId);

            Assert.Equal(testCase.Status, result.Status);
            Assert.Equal(testCase.ModelId, result.Plan?.Model.Id);
            Assert.Equal(testCase.ContextTokens, result.Plan?.Profile.ContextTokens);
            Assert.Equal(testCase.Precision, result.Plan?.Profile.KeyCachePrecision);
            Assert.Equal(testCase.RequiredBytes, result.RequiredTotalMemoryBytes);
            Assert.Equal(testCase.TotalGiB * GiB, result.DetectedTotalMemoryBytes);
            if (testCase.Status == LocalInferenceEligibilityStatus.Unsupported)
                Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
        }
    }

    [Theory]
    [InlineData(LocalModelCatalog.Qwen35BModelId, 5_120, 512, 2_720, 272, 8)]
    [InlineData(LocalModelCatalog.Qwen38_27BModelId, 16_384, 1_024, 8_704, 544, 8)]
    [InlineData(LocalModelCatalog.Qwen27BModelId, 16_384, 1_024, 8_704, 544, 8)]
    public void GetRequiredMemoryBytes_IncludesRecipeKvCacheAndWorkspace(
        string modelId,
        long expectedF16CacheMiB,
        long expectedF16DraftCacheMiB,
        long expectedQ8CacheMiB,
        long expectedQ8DraftCacheMiB,
        long expectedQ8WorkspaceGiB)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;
        LocalInferenceRunProfile f16Profile = LocalModelCatalog.GetProfiles(model)[0];
        LocalInferenceRunProfile q8Profile = LocalModelCatalog.GetProfiles(model)[1];

        long f16Required = LocalInferenceEligibility.GetRequiredMemoryBytes(model, f16Profile);
        long q8Required = LocalInferenceEligibility.GetRequiredMemoryBytes(model, q8Profile);

        Assert.Equal(
            model.Weights.SizeBytes +
            (expectedF16CacheMiB + expectedF16DraftCacheMiB) * 1024 * 1024 +
            LocalModelCatalog.RuntimeWorkspaceReserveBytes,
            f16Required);
        Assert.Equal(
            model.Weights.SizeBytes +
            (expectedQ8CacheMiB + expectedQ8DraftCacheMiB) * 1024 * 1024 +
            expectedQ8WorkspaceGiB * GiB,
            q8Required);
    }

    [Fact]
    public void Evaluate_RanksEligibleBeforeBusyAndUnsupportedAdapters()
    {
        GpuInfo unsupported = Gpu("NVIDIA incompatible", "GPU-old", 48, 48) with { CudaMajorVersion = 12 };
        GpuInfo busy = Gpu("NVIDIA busy", "GPU-busy", 32, 1);
        GpuInfo eligible = Gpu("NVIDIA ready", "GPU-ready", 32, 32);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, unsupported, busy, eligible),
            LocalModelCatalog.Qwen38_27BModelId);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal("GPU-ready", result.SelectedGpu?.StableId);
    }

    [Fact]
    public void Evaluate_IgnoresLegacySharedMemoryFields()
    {
        GpuInfo gpu = Gpu("NVIDIA generic unified memory", "GPU-shared", 8, 8) with
        {
            SharedGpuMemoryBytes = 16 * GiB,
            FreeSharedGpuMemoryBytes = null,
        };

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, gpu));

        // Separate shared-memory estimates are not added to CUDA-visible memory.
        // Qwen3.5 9B is retired, so the fallback is the smallest offered model, which on
        // ARM64 is Inkling 2 Mini (UD-IQ3_XXS).
        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal(8 * GiB, result.DetectedTotalMemoryBytes);
        Assert.Equal(8 * GiB, result.AvailableFreeMemoryBytes);
    }

    [Fact]
    public void Evaluate_RanksEligibleAdaptersByFreeThenTotalThenUuid()
    {
        GpuInfo moreTotal = Gpu("NVIDIA total", "GPU-z", 64, 42);
        GpuInfo moreFree = Gpu("NVIDIA free", "GPU-b", 48, 43);
        GpuInfo sameFreeAndTotalLowerUuid = Gpu("NVIDIA tie", "GPU-a", 48, 43);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, moreTotal, moreFree, sameFreeAndTotalLowerUuid),
            LocalModelCatalog.Qwen38_27BModelId);

        Assert.Equal("GPU-a", result.SelectedGpu?.StableId);
    }

    [Theory]
    [InlineData(null, 13, LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete)]
    [InlineData("GPU-cuda", 12, LocalInferenceEligibilityFailureCode.CudaCapabilityTooLow)]
    public void Evaluate_RequiresStableIdAndCompatibleCuda(
        string? stableId,
        int cudaMajor,
        LocalInferenceEligibilityFailureCode expectedFailure)
    {
        GpuInfo gpu = Gpu("NVIDIA arbitrary", stableId, 32, 32) with
        {
            CudaMajorVersion = cudaMajor,
        };

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, gpu));

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(expectedFailure, result.FailureCode);
    }

    [Fact]
    public void Evaluate_IdentifiedGpuWithoutMemoryIsIncompleteRatherThanAbsent()
    {
        GpuInfo gpu = Gpu("NVIDIA identified", "GPU-identified", 32, 32) with
        {
            GpuVisibleMemoryBytes = null,
            FreeGpuVisibleMemoryBytes = null,
        };

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.X64, gpu));

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete, result.FailureCode);
        Assert.Equal("GPU-identified", result.SelectedGpu?.StableId);
    }

    [Fact]
    public void Evaluate_ReportsNoNvidiaGpu()
    {
        var hardware = new HostHardwareInfo(
            RuntimeArchitecture.X64,
            null,
            null,
            [new GpuInfo(GpuVendor.Amd, "AMD GPU")],
            false);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);

        Assert.Equal(LocalInferenceSelectionFailureCode.NoNvidiaGpu, result.SelectionFailureCode);
    }

    private static HostHardwareInfo Hardware(RuntimeArchitecture architecture, params GpuInfo[] gpus) =>
        new(architecture, 64 * GiB, 48 * GiB, gpus, false, new(500 * GiB, 500 * GiB, true));

    private static GpuInfo Gpu(
        string name,
        string? stableId,
        long totalGiB,
        long freeGiB) =>
        new(
            GpuVendor.Nvidia,
            name,
            totalGiB * GiB,
            freeGiB * GiB,
            DriverVersion: "616.30",
            CudaMajorVersion: 13,
            StableId: stableId);

    /// <summary>
    /// Every Qwen3.6-35B-A3B recipe in the 2026-09-30 set runs MTP with n=2, not the
    /// catalog-wide default of 3. Both offered quantizations have to agree with it.
    /// </summary>
    [Theory]
    [InlineData(LocalModelCatalog.Qwen35BModelId)]
    [InlineData(LocalModelCatalog.Qwen35B_Q4KSModelId)]
    public void Qwen35BRecipes_UseTwoSpeculativeDraftTokens(string modelId)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;

        Assert.Equal(SpeculativeDecodingMode.DraftMtp, model.Recipe.SpeculativeDecoding);
        Assert.Equal(2, model.Recipe.SpeculativeDraftMaxTokens);
    }

    /// <summary>
    /// The retired 48GB-SKU quantization was only ever installed at that SKU's fixed
    /// 98,304-token tier. Retiring it must keep that profile, not collapse it onto the
    /// pre-profile native/F16 set, or an existing receipt stops resolving its profile.
    /// </summary>
    [Fact]
    public void RetiredSpark48GbModel_KeepsTheProfileItWasInstalledUnder()
    {
        LocalModelInfo? retired = LocalModelCatalog.FindInstalled(LocalModelCatalog.Qwen35B_IQ4XSModelId);

        Assert.NotNull(retired);
        Assert.True(LocalModelCatalog.IsLegacy(LocalModelCatalog.Qwen35B_IQ4XSModelId));

        LocalInferenceRunProfile profile = Assert.Single(LocalModelCatalog.GetProfiles(retired));
        Assert.Equal(LocalModelCatalog.RtxSpark48GbContextTokens, profile.ContextTokens);
    }

    [Fact]
    public void InstalledRetiredSpark48GbModel_RemainsEligibleWithoutRestoringFreshSelection()
    {
        HostHardwareInfo hardware = Hardware(
            RuntimeArchitecture.Arm64,
            Gpu("NVIDIA RTX Spark N1X", "GPU-spark", 45, 45));

        LocalInferenceEligibilityResult fresh = LocalInferenceEligibility.Evaluate(
            hardware,
            LocalModelCatalog.Qwen35B_IQ4XSModelId);
        LocalInferenceEligibilityResult installed = LocalInferenceEligibility.EvaluateInstalled(
            hardware,
            LocalModelCatalog.Qwen35B_IQ4XSModelId);

        Assert.Equal(LocalInferenceSelectionFailureCode.UnknownModel, fresh.SelectionFailureCode);
        Assert.True(installed.CanInstall);
        Assert.Equal(LocalModelCatalog.Qwen35B_IQ4XSModelId, installed.Plan!.Model.Id);
        Assert.Equal(LocalModelCatalog.RtxSpark48GbContextTokens, installed.Plan.Profile.ContextTokens);
    }

    /// <summary>
    /// The 48GB SKU is picked from a fixed table, so no capacity fit-test backstops it.
    /// Pin the recipe's required memory so a future quantization change cannot silently
    /// grow past what a 48GB-SKU Spark (~48.6e9 bytes visible) can actually hold.
    /// </summary>
    [Fact]
    public void Spark48GbRecipe_RequiredMemoryStaysWithinTheSku()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Hardware(RuntimeArchitecture.Arm64, Gpu("NVIDIA RTX Spark N1X", "GPU-spark", 45, 45)));

        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan!.Model.Id);
        Assert.Equal(LocalModelCatalog.NativeContextTokens, result.Plan.Profile.ContextTokens);
        Assert.Equal(35_963_865_184L, result.RequiredTotalMemoryBytes);

        // 45 GiB (48.32e9) under-states what a real 48GB-SKU Spark reports through
        // cuMemGetInfo (48.72e9 measured), so a fit here is the conservative check that
        // keeps this test honest if the pinned figure above is ever raised.
        Assert.NotNull(result.DetectedTotalMemoryBytes);
        Assert.True(result.RequiredTotalMemoryBytes <= result.DetectedTotalMemoryBytes);
    }

    [Theory]
    [InlineData("b10655-cuda13-x64", "b10655")]
    [InlineData("b10655-cuda13-arm64", "b10655")]
    [InlineData("b11026-cuda13-x64", "b11026")]
    [InlineData("b11026-cuda13-arm64", "b11026")]
    [InlineData("b11320-cuda13-x64", "b11320")]
    [InlineData("b11320-cuda13-arm64", "b11320")]
    public void FindInstalled_ResolvesRetiredRuntimeSoExistingInstallsStayLaunchable(
        string runtimeId,
        string expectedReleaseTag)
    {
        // An installation recorded before the runtime bump must keep resolving its own
        // receipt, otherwise updating the app strands it until setup repairs it.
        LlamaRuntimeVariant? installed = LlamaRuntimeCatalog.FindInstalled(runtimeId);

        Assert.NotNull(installed);
        Assert.Equal(runtimeId, installed.Id);
        Assert.Equal(expectedReleaseTag, installed.ReleaseTag);
        Assert.False(string.Equals(LlamaRuntimeCatalog.ReleaseTag, installed.ReleaseTag, StringComparison.Ordinal));
    }

    [Fact]
    public void RetiredRuntimeIsNeverOfferedForNewInstalls()
    {
        Assert.DoesNotContain(
            LlamaRuntimeCatalog.Variants,
            variant => variant.ReleaseTag != LlamaRuntimeCatalog.ReleaseTag);
        Assert.All(
            LlamaRuntimeCatalog.Variants,
            variant => Assert.Equal(LlamaRuntimeCatalog.ReleaseTag, variant.ReleaseTag));
    }

    [Fact]
    public void CurrentRuntimesPinEveryRequiredFileBySizeAndDigest()
    {
        foreach (LlamaRuntimeVariant runtime in LlamaRuntimeCatalog.Variants)
        {
            Assert.NotEmpty(runtime.RequiredFiles);
            Assert.Equal(
                runtime.RequiredFiles.Count,
                runtime.RequiredFiles.Select(file => file.FileName).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(
                runtime.RequiredFiles,
                file => file.FileName == LlamaRuntimeCatalog.ServerImplementationLibraryName);
            Assert.Contains(
                runtime.RequiredFiles,
                file => file.FileName == (runtime.Architecture == RuntimeArchitecture.X64
                    ? "ggml-cpu-x64.dll"
                    : "ggml-cpu.dll"));
            Assert.All(runtime.RequiredFiles, file =>
            {
                Assert.True(file.SizeBytes > 0);
                Assert.Equal(64, file.Sha256.Value.Length);
            });
        }
    }

    [Fact]
    public void CurrentRuntimeCarriesQwen4Support()
    {
        // llama.cpp added the qwen4 tokenizer and 35B-A3B shape in b12969 (PR #33626).
        Assert.True(int.Parse(LlamaRuntimeCatalog.ReleaseTag[1..], CultureInfo.InvariantCulture) >= 12_969);
        Assert.All(LlamaRuntimeCatalog.Variants, variant => Assert.Equal(new Version(13, 5), variant.CudaVersion));
    }

    [Fact]
    public void FindInstalled_RejectsUnknownRuntimeId()
    {
        Assert.Null(LlamaRuntimeCatalog.FindInstalled("b00000-cuda13-x64"));
        Assert.Null(LlamaRuntimeCatalog.FindInstalled(null));
    }

    /// <summary>
    /// The receipt published alpha.78 actually writes, read back off an x64 install of
    /// that build. Both halves have to resolve together: the reconciler looks the
    /// runtime up by <c>runtimeId</c> and the model up by <c>modelCatalogId</c>, and
    /// rejects the install outright if either lookup comes back empty. Pruning one of
    /// these entries would strand every published install behind a recipe-mismatch
    /// error, so pin the pair rather than the two ids separately.
    /// </summary>
    [Fact]
    public void PublishedAlphaReceipt_StillResolvesAfterTheRuntimeBump()
    {
        LlamaRuntimeVariant? runtime = LlamaRuntimeCatalog.FindInstalled("b11026-cuda13-x64");
        LocalModelInfo? model = LocalModelCatalog.FindInstalled(LocalModelCatalog.Qwen38_27BModelId);

        Assert.NotNull(runtime);
        Assert.Equal("b11026", runtime.ReleaseTag);
        Assert.NotNull(model);

        // The model is still the current recommendation for a dGPU box, so only the
        // runtime half is an upgrade. That asymmetry is the point: the install is
        // reusable as-is, and the 16.5 GB weights never need re-acquiring.
        Assert.NotEqual(LlamaRuntimeCatalog.ReleaseTag, runtime.ReleaseTag);
        Assert.False(LocalModelCatalog.IsLegacy(LocalModelCatalog.Qwen38_27BModelId));
    }
}
