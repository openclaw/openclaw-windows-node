// Engine seam between the JSONL protocol host and the Aion Instruct Preview SDK.
//
// Usage (host side):
//   var status = engine.GetStatus();                       // never loads a model
//   var result = await engine.GenerateAsync(request, ct);  // settles only when native work settles
//
// The production implementation is AionEngine; tests substitute a fake so the protocol is
// verified without the preview package or Windows AI runtime.
namespace OpenClaw.WindowsAi.Helper.Protocol;

internal interface IHelperEngine
{
    /// <summary>
    /// Reports package presence and in-process model state without activating the framework,
    /// creating a model or acquiring execution providers.
    /// </summary>
    EngineStatus GetStatus();

    /// <summary>
    /// Runs one stateless generation. Cancellation is a request only: the returned task must not
    /// complete until the native operation settles, so the host can keep its single-generation gate.
    /// </summary>
    Task<EngineGenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken);
}

internal sealed record GenerationRequest(
    string Prompt,
    string? SystemPrompt,
    float? Temperature,
    float? TopP,
    uint? TopK);

/// <summary>Terminal engine result. Detail and HResult never carry prompt or exception text.</summary>
internal sealed record EngineGenerationResult(
    string Outcome,
    string? Text = null,
    int? HResult = null,
    string? Detail = null);

/// <summary>Presence of one runtime framework package, as verified by the OS package graph.</summary>
internal sealed record PackagePresence(string State, int? HResult = null, string? Detail = null)
{
    public const string Present = "present";
    public const string Missing = "missing";
    public const string Unknown = "unknown";
}

internal sealed record EngineStatus(
    string ProcessArchitecture,
    bool ArchitectureSupported,
    PackagePresence WindowsAppRuntime,
    PackagePresence AionFramework,
    string ModelState)
{
    public const string ModelNotLoaded = "not_loaded";
    public const string ModelLoading = "loading";
    public const string ModelLoaded = "loaded";
    public const string ModelFaulted = "faulted";
}
