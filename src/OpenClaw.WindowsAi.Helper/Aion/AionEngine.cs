// Production IHelperEngine over the Aion Instruct Preview SDK (AionInstructPreview.Text 1.1.1).
//
// Usage:
//   using var engine = new AionEngine();
//   EngineStatus status = engine.GetStatus();                        // package graph only
//   EngineGenerationResult result = await engine.GenerateAsync(request, ct);
//
// Contract notes from the package README and IDL:
// - The SDK exposes no readiness or execution-provider control API. The first CreateAsync may
//   acquire a compatible execution provider, which is why the host gates generation behind an
//   explicit operator flag.
// - Errors are reported only as HRESULTs; exception messages may contain rejected content.
// - Close does not cancel accepted work, so cancellation is forwarded to the operation and the
//   returned task settles only when native work settles.
// - After an unexpected failure the engine is faulted; the owner restarts the helper process.
using System.Runtime.InteropServices;
using AionInstructPreview.Text;
using OpenClaw.WindowsAi.Helper.Protocol;

namespace OpenClaw.WindowsAi.Helper.Aion;

internal sealed class AionEngine : IHelperEngine, IDisposable
{
    public const int ContentModerationRejected = unchecked((int)0x8A1F0202);

    private readonly object _sync = new();
    private bool _activated;
    private bool _faulted;
    private bool _disposed;
    private int _activeOperations;
    private Task<LoadOutcome>? _load;
    private LanguageModel? _model;

    public EngineStatus GetStatus()
    {
        string modelState;
        lock (_sync)
        {
            modelState = _faulted ? EngineStatus.ModelFaulted
                : _model is not null ? EngineStatus.ModelLoaded
                : _load is not null ? EngineStatus.ModelLoading
                : EngineStatus.ModelNotLoaded;
        }

        return new EngineStatus(
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            FrameworkDependency.IsArchitectureSupported,
            FrameworkDependency.Probe(FrameworkDependency.WindowsAppRuntime),
            FrameworkDependency.Probe(FrameworkDependency.Aion),
            modelState);
    }

    public async Task<EngineGenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!FrameworkDependency.IsArchitectureSupported)
            return new EngineGenerationResult(HelperOutcome.UnsupportedArchitecture);

        Task<LoadOutcome> load;
        TaskCompletionSource<LoadOutcome>? loadOwner = null;
        lock (_sync)
        {
            if (_faulted || _disposed)
                return new EngineGenerationResult(HelperOutcome.RestartRequired);
            if (_load is null)
            {
                loadOwner = new TaskCompletionSource<LoadOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                _load = loadOwner.Task;
            }
            load = _load;
            _activeOperations++;
        }

        try
        {
            // Native activation and model creation can block, so they run outside _sync and status
            // keeps answering "loading" meanwhile. A load is never abandoned midway; cancellation is
            // honored after it settles.
            if (loadOwner is not null)
                loadOwner.SetResult(await InitializeAsync().ConfigureAwait(false));
            var outcome = await load.ConfigureAwait(false);
            if (outcome.Failure is { } failure)
                return failure;

            cancellationToken.ThrowIfCancellationRequested();
            return await GenerateWithModelAsync(outcome.Model!, request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
                _activeOperations--;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            // Closing a model does not cancel accepted work; leave it to process exit instead.
            if (_activeOperations == 0)
            {
                _model?.Dispose();
                _model = null;
            }
        }
    }

    private EngineGenerationResult? Activate()
    {
        foreach (var package in new[] { FrameworkDependency.WindowsAppRuntime, FrameworkDependency.Aion })
        {
            var hr = FrameworkDependency.Activate(package);
            if (hr != 0)
                return new EngineGenerationResult(HelperOutcome.FrameworkMissing, HResult: hr, Detail: package.FamilyName);
        }
        return null;
    }

    // Called only by the operation that installed _load, never while holding _sync.
    private async Task<LoadOutcome> InitializeAsync()
    {
        if (!_activated)
        {
            EngineGenerationResult? activationFailure;
            try
            {
                activationFailure = Activate();
            }
            catch (Exception ex)
            {
                activationFailure = new EngineGenerationResult(HelperOutcome.FrameworkMissing, HResult: ex.HResult, Detail: "activation_exception");
            }

            if (activationFailure is not null)
            {
                // Activation has no side effect to undo, so a later request may retry it.
                lock (_sync)
                    _load = null;
                return new LoadOutcome(null, activationFailure);
            }
            _activated = true;
        }

        try
        {
            var model = await LanguageModel.CreateAsync();
            lock (_sync)
                _model = model;
            return new LoadOutcome(model, null);
        }
        catch (Exception ex)
        {
            MarkFaulted();
            return new LoadOutcome(null, new EngineGenerationResult(HelperOutcome.ModelLoadFailed, HResult: ex.HResult));
        }
    }

    private sealed record LoadOutcome(LanguageModel? Model, EngineGenerationResult? Failure);

    private async Task<EngineGenerationResult> GenerateWithModelAsync(
        LanguageModel model,
        GenerationRequest request,
        CancellationToken cancellationToken)
    {
        LanguageModelContext context;
        try
        {
            context = request.SystemPrompt is null ? model.CreateContext() : model.CreateContext(request.SystemPrompt);
        }
        catch (Exception ex) when (ex.HResult == ContentModerationRejected)
        {
            return new EngineGenerationResult(HelperOutcome.PromptBlocked, HResult: ex.HResult, Detail: "system_prompt");
        }
        catch (Exception ex)
        {
            MarkFaulted();
            return new EngineGenerationResult(HelperOutcome.Failed, HResult: ex.HResult, Detail: "create_context_failed");
        }

        using (context)
        {
            var options = new LanguageModelOptions();
            if (request.Temperature is { } temperature)
                options.Temperature = temperature;
            if (request.TopP is { } topP)
                options.TopP = topP;
            if (request.TopK is { } topK)
                options.TopK = topK;

            var operation = model.GenerateResponseAsync(context, request.Prompt, options);
            using var registration = cancellationToken.Register(static state =>
            {
                try
                {
                    ((Windows.Foundation.IAsyncInfo)state!).Cancel();
                }
                catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                {
                    // The operation already completed; completion wins the race.
                }
            }, operation);

            LanguageModelResponseResult result;
            try
            {
                result = await operation;
            }
            catch (Exception ex) when (ex.HResult == ContentModerationRejected)
            {
                return new EngineGenerationResult(HelperOutcome.PromptBlocked, HResult: ex.HResult);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                MarkFaulted();
                return new EngineGenerationResult(HelperOutcome.Failed, HResult: ex.HResult, Detail: "generate_failed");
            }

            return Map(result);
        }
    }

    private EngineGenerationResult Map(LanguageModelResponseResult result)
    {
        switch (result.Status)
        {
            case LanguageModelResponseStatus.Complete:
                return new EngineGenerationResult(HelperOutcome.Ok, result.Text);
            case LanguageModelResponseStatus.BlockedByPolicy:
                return new EngineGenerationResult(HelperOutcome.BlockedByPolicy);
            case LanguageModelResponseStatus.PromptLargerThanContext:
                return new EngineGenerationResult(HelperOutcome.ContextExceeded);
            case LanguageModelResponseStatus.PromptBlockedByContentModeration:
                return new EngineGenerationResult(HelperOutcome.PromptBlocked);
            case LanguageModelResponseStatus.ResponseBlockedByContentModeration:
                return new EngineGenerationResult(HelperOutcome.ResponseBlocked);
            case LanguageModelResponseStatus.Error:
                MarkFaulted();
                return new EngineGenerationResult(HelperOutcome.Failed, Detail: "sdk_error_status");
            default:
                MarkFaulted();
                return new EngineGenerationResult(HelperOutcome.Failed, Detail: "unexpected_status");
        }
    }

    private void MarkFaulted()
    {
        lock (_sync)
            _faulted = true;
    }
}
