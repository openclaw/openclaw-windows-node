// Unpackaged activation of the Windows App Runtime and Aion Instruct Preview framework packages,
// adapted from Microsoft's Aion-Instruct-Preview-Sample unpackaged console
// (FrameworkDependency.cs at 34912e760da049103b44dfa84d99f5f63036867f).
//
// Usage:
//   PackagePresence aion = FrameworkDependency.Probe(FrameworkDependency.Aion);  // pin, verify, unpin
//   int hr = FrameworkDependency.Activate(FrameworkDependency.Aion);              // process-lifetime, one-way
//
// Probe creates a verified process-lifetime dependency and deletes it immediately. It never
// calls AddPackageDependency, so it does not put the framework on the DLL search path, load
// the model or acquire execution providers. Activate is used only by an allowed generation.
using System.Runtime.InteropServices;
using OpenClaw.WindowsAi.Helper.Protocol;

namespace OpenClaw.WindowsAi.Helper.Aion;

internal sealed record FrameworkPackage(string FamilyName, ulong MinVersion);

internal static partial class FrameworkDependency
{
    public static readonly FrameworkPackage WindowsAppRuntime =
        new("Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe", (2UL << 48) | (1UL << 16));

    // The sample passes 1.1.0.0, but its README requires framework 1.1.0.2 on AMD Ryzen AI, and the
    // pinned release ships 1.1.0.2 for both architectures. Requiring 1.1.0.2 everywhere avoids
    // admitting an unsupported AMD framework without adding CPU-vendor detection.
    public static readonly FrameworkPackage Aion =
        new("Microsoft.AionInstructPreview.Framework.1.0_8wekyb3d8bbwe", (1UL << 48) | (1UL << 32) | 2UL);

    // STATEREPOSITORY_E_DEPENDENCY_NOT_RESOLVED: no installed package satisfies the criteria.
    public const int DependencyNotResolved = unchecked((int)0x80670016);

    // PackageDependencyProcessorArchitectures (appmodel.h)
    private const int ArchArm64 = 0x10;
    private const int ArchX64 = 0x4;
    private const int LifetimeKindProcess = 0;
    private const int OptionsVerifyResolution = 0;

    public static bool IsArchitectureSupported =>
        RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64;

    public static PackagePresence Probe(FrameworkPackage package)
    {
        if (!IsArchitectureSupported)
            return new PackagePresence(PackagePresence.Unknown, null, "unsupported_architecture");

        IntPtr id;
        int hr;
        try
        {
            hr = TryCreatePackageDependency(IntPtr.Zero, package.FamilyName, package.MinVersion,
                ProcessorArchitecture, LifetimeKindProcess, null, OptionsVerifyResolution, out id);
        }
        catch (EntryPointNotFoundException)
        {
            return new PackagePresence(PackagePresence.Unknown, null, "dynamic_dependency_api_unavailable");
        }

        if (hr == DependencyNotResolved)
            return new PackagePresence(PackagePresence.Missing, hr);
        if (hr != 0)
            return new PackagePresence(PackagePresence.Unknown, hr, "dependency_query_failed");

        try
        {
            var name = Marshal.PtrToStringUni(id);
            if (name is not null)
                DeletePackageDependency(name);
        }
        finally
        {
            HeapFree(GetProcessHeap(), 0, id);
        }
        return new PackagePresence(PackagePresence.Present);
    }

    /// <summary>Returns 0 on success, otherwise the failing HRESULT.</summary>
    public static int Activate(FrameworkPackage package)
    {
        IntPtr id;
        int hr;
        try
        {
            hr = TryCreatePackageDependency(IntPtr.Zero, package.FamilyName, package.MinVersion,
                ProcessorArchitecture, LifetimeKindProcess, null, OptionsVerifyResolution, out id);
        }
        catch (EntryPointNotFoundException ex)
        {
            return ex.HResult;
        }
        if (hr != 0)
            return hr;

        // Process-lifetime dependencies are released automatically at process exit.
        hr = AddPackageDependency(id, 0, 0, out _, out var fullName);
        HeapFree(GetProcessHeap(), 0, id);
        if (fullName != IntPtr.Zero)
            HeapFree(GetProcessHeap(), 0, fullName);
        return hr;
    }

    private static int ProcessorArchitecture =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? ArchArm64 : ArchX64;

    [LibraryImport("kernelbase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int TryCreatePackageDependency(
        IntPtr user,
        string packageFamilyName,
        ulong minVersion,
        int processorArchitectures,
        int lifetimeKind,
        string? lifetimeArtifact,
        int options,
        out IntPtr packageDependencyId);

    [LibraryImport("kernelbase.dll")]
    private static partial int AddPackageDependency(
        IntPtr packageDependencyId,
        int rank,
        int options,
        out IntPtr packageDependencyContext,
        out IntPtr packageFullName);

    [LibraryImport("kernelbase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeletePackageDependency(string packageDependencyId);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetProcessHeap();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HeapFree(IntPtr heap, uint flags, IntPtr memory);
}
