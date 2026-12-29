// Exercises the installed Whisper processor against a controlled native boundary, without a model download.
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenClaw.Shared.Audio;
using OpenClaw.TestSupport;
using Whisper.net;

namespace OpenClaw.Shared.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WhisperNativeBoundaryCollection
{
    public const string Name = "Whisper native boundary";
}

/// <summary>Protects the service gate using the real package's cancellation and disposal code.</summary>
[Collection(WhisperNativeBoundaryCollection.Name)]
public sealed class WhisperCancellationLifetimeTests
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_WHISPER_STEP_TIMEOUT_SECONDS"), out var seconds)
            ? Math.Max(30, seconds) : 30);
    // This is a bounded negative-progress observation, not an inference/readiness delay.
    private static readonly TimeSpan NoEarlyCompletionWindow = TimeSpan.FromMilliseconds(250);

    [Theory]
    [InlineData("dispose")]
    [InlineData("unload")]
    [InlineData("reload")]
    public async Task CancellationBeforeFirstSegment_DrainsNativeInferenceBeforeModelMutation(string mutation)
    {
        using var native = new NativeBoundary();
        using var modelFile = new TempDirectory();
        var modelPath = Path.Combine(modelFile.Path, "controlled-model.bin");
        File.WriteAllBytes(modelPath, [0]);
        var service = new SpeechToTextService(NullLogger.Instance);
        Task<List<TranscriptionResult>>? transcription = null;
        Task? modelMutation = null;
        using var cancellation = new CancellationTokenSource();
        try
        {
            service.LoadModel(modelPath);
            transcription = service.TranscribeAsync(new float[160], "en", cancellation.Token);
            await native.Started.Task.WaitAsync(StepTimeout);
            cancellation.Cancel();
            native.CancellationRequested.Set();
            await native.AbortObserved.Task.WaitAsync(StepTimeout);

            var mutationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            modelMutation = Task.Factory.StartNew(() =>
            {
                mutationEntered.SetResult();
                switch (mutation)
                {
                    case "dispose": service.Dispose(); break;
                    case "unload": service.UnloadModel(); break;
                    case "reload": service.LoadModel(modelPath); break;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await mutationEntered.Task.WaitAsync(StepTimeout);

            // test-timing-exception: Bounded negative-progress probe while native inference is explicitly held.
            await Task.WhenAny(transcription, modelMutation, Task.Delay(NoEarlyCompletionWindow));
            Assert.False(transcription.IsCompleted,
                "Transcription completed before native inference exited: " + transcription.Exception);
            Assert.False(modelMutation.IsCompleted, "Model mutation passed the service gate during native inference.");
            Assert.False(native.ModelFreed.Task.IsCompleted, "The native model was freed during inference.");
            Assert.False(native.StateFreed.Task.IsCompleted, "The native state was freed during inference.");
        }
        finally
        {
            native.AllowReturn.Set();
            if (transcription is not null)
            {
                var error = await Record.ExceptionAsync(() => transcription.WaitAsync(StepTimeout));
                // Cleanup must drain the processor even when an earlier assertion fails.
                if (native.Started.Task.IsCompletedSuccessfully)
                    await native.StateFreed.Task.WaitAsync(StepTimeout);
                if (error is not null && error is not OperationCanceledException)
                    native.TranscriptionError = error;
            }
            if (modelMutation is not null)
                await modelMutation.WaitAsync(StepTimeout);
            service.Dispose();
        }

        Assert.Null(native.TranscriptionError);
        Assert.True(transcription!.IsCanceled, "Cancellation must stay cancellation, not success or a disposal error.");
        Assert.True(native.ModelFreed.Task.IsCompleted);
        Assert.False(native.FreedWhileRunning);
        Assert.Null(native.NativeError);
    }

    [Fact]
    public async Task UpstreamCancellation_EndsEnumerationBeforeNativeReturn_AndRequiresAsyncDisposal()
    {
        using var native = new NativeBoundary();
        using var factory = WhisperFactory.FromBuffer(new byte[1]);
        var processor = factory.CreateBuilder().WithLanguage("en").Build();
        using var cancellation = new CancellationTokenSource();
        var enumeration = Task.Run(async () =>
        {
            await foreach (var _ in processor.ProcessAsync(new float[160], cancellation.Token))
                Assert.Fail("The controlled native call must not emit a segment.");
        });
        Task? disposal = null;
        try
        {
            await native.Started.Task.WaitAsync(StepTimeout);
            cancellation.Cancel();
            native.CancellationRequested.Set();
            await native.AbortObserved.Task.WaitAsync(StepTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumeration.WaitAsync(StepTimeout));
            Assert.False(native.StateFreed.Task.IsCompleted);
            var error = Assert.Throws<Exception>(() => processor.Dispose());
            Assert.Contains("Cannot dispose while processing", error.Message);
            disposal = processor.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            native.AllowReturn.Set();
            if (native.Started.Task.IsCompletedSuccessfully)
                await native.StateFreed.Task.WaitAsync(StepTimeout);
            await (disposal ?? processor.DisposeAsync().AsTask()).WaitAsync(StepTimeout);
        }
        Assert.Null(native.NativeError);
    }

    /// <summary>
    /// Replaces only the package's INativeWhisper boundary, as upstream ProcessingFailureTests does.
    /// Reflection avoids a production test hook or another mock dependency for its internal interface.
    /// Real factory, builder, WAV parser, processor, abort callback and async disposal remain in use.
    /// The nonparallel collection and restoration prevent the temporary native runtime swap leaking.
    /// This proves managed/native ownership, not whisper.cpp accuracy or native model loading.
    /// </summary>
    public sealed class NativeBoundary : IDisposable
    {
        private readonly object _loadResult;
        private readonly FieldInfo _nativeField;
        private readonly object _previous;
        private volatile bool _running;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AbortObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ModelFreed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StateFreed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim CancellationRequested { get; } = new();
        public ManualResetEventSlim AllowReturn { get; } = new();
        public bool FreedWhileRunning { get; private set; }
        public Exception? NativeError { get; private set; }
        public Exception? TranscriptionError { get; set; }

        public NativeBoundary()
        {
            var assembly = typeof(WhisperFactory).Assembly;
            var library = assembly.GetType("Whisper.net.Internals.WhisperLibrary", throwOnError: true)!;
            // Initialize the packaged runtime normally before replacing its native calls.
            _ = library.GetProperty("NativeWhisper")!.GetValue(null);
            var lazy = library.GetField("LibraryLoaded", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            _loadResult = lazy.GetType().GetProperty("Value")!.GetValue(lazy)!;
            _nativeField = _loadResult.GetType().GetField("NativeWhisper")!;
            _previous = _nativeField.GetValue(_loadResult)!;
            var proxy = DispatchProxy.Create(_nativeField.FieldType, typeof(NativeProxy));
            ((NativeProxy)proxy).Boundary = this;
            _nativeField.SetValue(_loadResult, proxy);
        }

        private object? InvokeNative(string name, object?[] args, Type returnType)
        {
            switch (name)
            {
                case "Whisper_Init_With_Params_No_State":
                case "Whisper_Init_From_File_With_Params_No_State":
                case "Whisper_Init_From_Buffer_With_Params_No_State": return new IntPtr(1);
                case "Whisper_Init_State": return new IntPtr(2);
                case "Whisper_Full_Default_Params_By_Ref":
                    var parametersType = typeof(WhisperFactory).Assembly.GetType("Whisper.net.Native.WhisperFullParams", true)!;
                    var parameters = Activator.CreateInstance(parametersType)!;
                    parametersType.GetField("Strategy")!.SetValue(parameters, args[0]);
                    var memory = Marshal.AllocHGlobal(Marshal.SizeOf(parametersType));
                    Marshal.StructureToPtr(parameters, memory, false);
                    return memory;
                case "Whisper_Free_Params": Marshal.FreeHGlobal((IntPtr)args[0]!); return null;
                case "Whisper_Free":
                    FreedWhileRunning |= _running;
                    ModelFreed.TrySetResult();
                    return null;
                case "Whisper_Free_State":
                    FreedWhileRunning |= _running;
                    StateFreed.TrySetResult();
                    return null;
                case "Whisper_Full_With_State":
                    _running = true;
                    try
                    {
                        Started.TrySetResult();
                        if (!CancellationRequested.Wait(StepTimeout))
                            throw new TimeoutException("The test did not request cancellation.");
                        var nativeParameters = args[2]!;
                        var type = nativeParameters.GetType();
                        var abort = Marshal.GetDelegateForFunctionPointer<AbortCallback>(
                            (IntPtr)type.GetField("OnAbort")!.GetValue(nativeParameters)!);
                        Assert.Equal((byte)1, abort((IntPtr)type.GetField("OnAbortUserData")!.GetValue(nativeParameters)!));
                        AbortObserved.TrySetResult();
                        if (!AllowReturn.Wait(StepTimeout))
                            throw new TimeoutException("The test did not release native inference.");
                        return -6;
                    }
                    catch (Exception error)
                    {
                        NativeError = error;
                        AbortObserved.TrySetException(error);
                        return -6;
                    }
                    finally { _running = false; }
                default: throw new NotSupportedException("Unexpected native call: " + name + " -> " + returnType);
            }
        }

        public void Dispose()
        {
            AllowReturn.Set();
            _nativeField.SetValue(_loadResult, _previous);
            CancellationRequested.Dispose();
            AllowReturn.Dispose();
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte AbortCallback(IntPtr context);

        /// <summary>Adapts the internal package delegate getters; it implements no processing lifecycle.</summary>
        public class NativeProxy : DispatchProxy
        {
            public NativeBoundary Boundary { get; set; } = null!;
            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method!.Name == "Dispose") return null;
                if (!method.Name.StartsWith("get_", StringComparison.Ordinal))
                    throw new NotSupportedException(method.Name);
                var signature = method.ReturnType.GetMethod("Invoke")!;
                var parameters = signature.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                var call = Expression.Call(Expression.Constant(Boundary),
                    typeof(NativeBoundary).GetMethod(nameof(InvokeNative), BindingFlags.Instance | BindingFlags.NonPublic)!,
                    Expression.Constant(method.Name[4..]),
                    Expression.NewArrayInit(typeof(object), parameters.Select(p => Expression.Convert(p, typeof(object)))),
                    Expression.Constant(signature.ReturnType));
                Expression body = signature.ReturnType == typeof(void)
                    ? Expression.Block(call, Expression.Empty()) : Expression.Convert(call, signature.ReturnType);
                return Expression.Lambda(method.ReturnType, body, parameters).Compile();
            }
        }
    }
}
