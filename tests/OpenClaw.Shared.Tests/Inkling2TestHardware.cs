using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Hardware snapshots shared by the Inkling 2 Mini eligibility and tier-routing tests.
/// Every host has ample system memory and disk, so only the GPU and its CUDA driver
/// version decide the outcome.
/// Usage:
///   HostHardwareInfo host = Inkling2TestHardware.Host(RuntimeArchitecture.X64, Inkling2TestHardware.Discrete(16 * GiB));
/// </summary>
internal static class Inkling2TestHardware
{
    public const long GiB = 1024L * 1024 * 1024;
    public const string SparkId = "GPU-spark";
    public const string DiscreteId = "GPU-discrete";
    public const string SparkName = "NVIDIA RTX Spark N1X";

    public static LocalModelInfo Iq3 => LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId)!;
    public static LocalModelInfo Q4 => LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniQ4KXlModelId)!;

    public static HostHardwareInfo Host(RuntimeArchitecture architecture, params GpuInfo[] gpus) =>
        new(architecture, 64 * GiB, 48 * GiB, gpus, false, new LocalAiDiskSpaceInfo(500 * GiB, 500 * GiB, false));

    public static GpuInfo Spark(long totalGiB, int? cudaMinor = 5, int cudaMajor = 13, string stableId = SparkId) =>
        new(
            GpuVendor.Nvidia,
            SparkName,
            totalGiB * GiB,
            totalGiB * GiB,
            DriverVersion: "616.30",
            CudaMajorVersion: cudaMajor,
            StableId: stableId,
            CudaMinorVersion: cudaMinor);

    public static GpuInfo Discrete(long totalBytes, int? cudaMinor = 5, int cudaMajor = 13, string stableId = DiscreteId) =>
        new(
            GpuVendor.Nvidia,
            "NVIDIA GeForce RTX 5080",
            totalBytes,
            totalBytes,
            DriverVersion: "616.30",
            CudaMajorVersion: cudaMajor,
            StableId: stableId,
            CudaMinorVersion: cudaMinor);

    public static long Required(LocalModelInfo model, string profileId) =>
        LocalInferenceEligibility.GetRequiredMemoryBytes(model, LocalModelCatalog.FindProfile(model, profileId)!);

    public static string[] OfferedModelIds(HostHardwareInfo hardware, string? configuredModelId = null) =>
        LocalInferenceEligibility
            .OfferedPlans(hardware, id => LocalInferenceEligibility.Evaluate(hardware, id), configuredModelId)
            .Select(plan => plan.Model.Id)
            .ToArray();

    /// <summary>Every catalog model that qualifies, which is what a picker listed before any narrowing.</summary>
    public static string[] QualifyingModelIds(HostHardwareInfo hardware) =>
        LocalModelCatalog.Models
            .Where(model => LocalInferenceEligibility.Evaluate(hardware, model.Id) is { CanOffer: true, Plan: not null })
            .Select(model => model.Id)
            .ToArray();
}
