# OpenClaw Windows AI helper (experimental)

`OpenClaw.WindowsAi.Helper` is an experimental, unpackaged .NET console helper. It
lets a same-PC Gateway provider (in the style of `apple-fm`) reach the Microsoft
Aion Instruct Preview on-device text model over a bounded JSONL stdin/stdout
protocol. It is not part of Companion, the repository solution, `build.ps1`, CI, any
installer, or the Windows node command surface, and it does not use
`node.invoke`.

## License and distribution limits

The helper compiles against the preview NuGet package
`AionInstructPreview.Text.Framework` 1.1.1. Its EULA limits use to development
and testing, prohibits distribution and live or production use, prohibits
offering it as a stand-alone product, and is time-limited. The package does not
set `requireLicenseAcceptance`, so use is the acceptance. Review the EULA in the
release before building.

Do not check in, package, publish, or redistribute the nupkg, the framework
MSIX, model payloads, NPU execution providers, or the helper's build output
(which contains Windows App SDK and Aion runtime DLLs).

## Acquire the build package

The package is not on nuget.org. Download it from the official release
[microsoft/Aion-Instruct-Preview-Sample v1.1.0.2](https://github.com/microsoft/Aion-Instruct-Preview-Sample/releases/tag/v1.1.0.2)
(tag commit `34912e760da049103b44dfa84d99f5f63036867f`) and verify it before use:

```powershell
$nupkg = 'artifacts\aion-nuget-packages\AionInstructPreview.Text.Framework.1.1.1.nupkg'
(Get-FileHash $nupkg -Algorithm SHA256).Hash   # expect 057A96339B76742B050E20F0A1FB796FB4323942D81613B4D580756E5BAAFCDE
dotnet nuget verify $nupkg                      # expect a valid Microsoft author signature
```

`artifacts\` is gitignored. `nuget.config` in this folder maps only that package
ID to the local folder and resolves everything else from nuget.org.

## Build

```powershell
$env:NUGET_PACKAGES = "<task-owned cache directory>"   # optional, keeps preview packages out of the shared cache
dotnet build src\OpenClaw.WindowsAi.Helper\OpenClaw.WindowsAi.Helper.csproj -c Release                 # native architecture
dotnet build src\OpenClaw.WindowsAi.Helper\OpenClaw.WindowsAi.Helper.csproj -c Release -p:Platform=x64
```

The project is framework-dependent (`SelfContained=false`). Running the x64 build
needs an x64 .NET 10 runtime. `Microsoft.WindowsAppSDK.Foundation` is pinned to
2.0.20 because the package's `Microsoft.WindowsAppSDK.AI` 2.0.185 dependency
requests Foundation 2.0.19, which is not published (NU1603).

Protocol tests use a fake engine and do not need the preview package:

```powershell
dotnet test tests\OpenClaw.WindowsAi.Helper.Tests\OpenClaw.WindowsAi.Helper.Tests.csproj
```

## Runtime requirements and gates

Generation requires all of the following. The helper never installs any of
them:

- An ARM64 or x64 process.
- The Windows App Runtime framework and the Aion Instruct Preview framework MSIX
  (`Microsoft.AionInstructPreview.Framework.1.0_8wekyb3d8bbwe`) version 1.1.0.2
  or newer. The sample accepts 1.1.0.0 but documents 1.1.0.2 as the AMD
  minimum, and the pinned release ships 1.1.0.2 for both architectures, so the
  helper requires 1.1.0.2 everywhere. The helper adds both as process-lifetime
  dynamic dependencies, as the unpackaged sample does.
- A supported NPU and its Windows ML execution provider. The pinned preview
  lists Qualcomm Snapdragon (QNN), Intel Lunar Lake (OpenVINO) and AMD Ryzen AI
  (VitisAI). Other NPU devices, including ones Windows reports as healthy, are
  not evidence of Aion support, and `architecture.supported` describes only the
  process architecture.

The SDK has no readiness query and no way to suppress execution-provider
acquisition. Per the SDK README, Windows ML acquires a compatible catalog
execution provider during model initialization if needed, and there is no CPU
fallback. Because of this, **generation is disabled by default**. It is enabled
only by the explicit operator flag:

```text
OpenClaw.WindowsAi.Helper.exe [--allow-execution-provider-acquisition]
```

Any other argument prints usage to stderr and exits with code 64. Without the
flag, `generate` returns `generation_disabled` and never touches the SDK.

`status` probes only package-graph presence (`TryCreatePackageDependency` with
verification and no `AddPackageDependency`). It does not load the model and
cannot prove NPU readiness, so `npuReadiness` is always `unknown`.

## Protocol (version 1)

Each stdout line is one compact UTF-8 JSON object. Stdin is read as UTF-8 lines.
Native code that writes to the original stdout handle cannot corrupt the
protocol stream, because the helper duplicates the stdout handle and then points
the process's standard output at stderr. A usable stderr handle is therefore
required: if it is missing or `SetStdHandle` fails, the helper writes the Win32
error to stderr and exits with code 71 before sending hello. Writes through a C
runtime file descriptor 1 opened before this redirect remain a residual risk.
Stderr is diagnostic only, not a protocol.

### Hello

The first line identifies the process boot and its limits:

```json
{"v":1,"type":"hello","protocol":1,"helper":"openclaw-windows-ai-helper","bootId":"<guid>","sdk":{"package":"AionInstructPreview.Text.Framework","version":"1.1.1"},"generationEnabled":false,"limits":{"defaultDeadlineMs":600000,"maxDeadlineMs":1800000,"maxRequestChars":4194304,"maxPromptUtf8Bytes":1048576}}
```

`bootId` changes on every start. Model state and in-flight work belong to that
boot only.

### Requests and results

Every request needs `"v":1` and a non-empty string `id` of up to 128 characters.
Every request receives exactly one result with that `id`. Results can arrive out
of order: `status` is answered while a generation runs.

```json
{"v":1,"id":"s1","op":"status"}
{"v":1,"id":"g1","op":"generate","prompt":"Summarize this.","system":"Be brief.","temperature":0.7,"topP":0.9,"topK":40,"deadlineMs":120000}
```

| Field | Rule |
|---|---|
| `prompt` | Required, non-empty, at most `maxPromptUtf8Bytes` of UTF-8 |
| `system` | Optional. Omitted or `null` uses the SDK's default assistant context. `""` means no system message |
| `temperature` | Optional, finite, at least 0 |
| `topP` | Optional, 0 to 1 |
| `topK` | Optional integer, at least 1 |
| `deadlineMs` | Optional, 1 to `maxDeadlineMs`. Defaults to `defaultDeadlineMs` |

Omitted sampling fields keep the SDK defaults. A successful generation returns
`{"outcome":"ok","op":"generate","text":"..."}`.
Unknown generation fields, including `maxTokens`, are rejected with
`invalid_request` and `unsupported_field`; the SDK cannot enforce a token cap.
Unpaired UTF-16 surrogate escapes are rejected with `invalid_utf16`, preserving
the request ID when it has already been decoded.

### Outcomes

| Outcome | Meaning |
|---|---|
| `ok` | Status, or a completed generation with `text` |
| `invalid_request` | `detail` names the rule, for example `malformed_json`, `invalid_id`, `prompt_too_large`, `request_too_large`, `duplicate_in_flight_id` |
| `unsupported_version`, `unknown_op` | Request is not protocol version 1, or `op` is unknown |
| `busy` | Another generation holds the single-generation gate |
| `generation_disabled` | The process was started without the acquisition flag |
| `unsupported_architecture` | The process is neither ARM64 nor x64 |
| `framework_missing` | A framework dependency failed. `hresult` and the package family are included |
| `model_load_failed` | `LanguageModel.CreateAsync` failed. Restart the helper |
| `restart_required` | An earlier SDK failure faulted this boot. Restart the helper |
| `blocked_by_policy`, `prompt_blocked`, `response_blocked`, `context_exceeded` | Mapped from the SDK response status or moderation rejection |
| `failed` | SDK or engine error. Only `hresult` and a fixed `detail` are returned, never exception text |
| `timeout` | The deadline expired. See lifecycle below |
| `shutting_down` | Stdin closed and the generation honored cancellation |

### Lifecycle and cancellation

- Only one generation runs per process. `busy` is reported until it settles.
- A `timeout` result includes `"cancellationRequested":true,"settled":false`.
  The outcome is unknown, not a terminal failure. The SDK cancellation request
  may not stop native work. The gate stays held until the operation settles,
  and no second result is sent. Poll `status` until `busy` is `false`, or
  terminate the process.
- An engine call that blocks before returning its task still times out: the
  deadline is armed before dispatch, and the SDK call runs on a dedicated owned
  worker thread. Framework activation and model creation run outside the
  engine's state lock, so `status` keeps answering `"model":"loading"` while
  they block.
- Cancellation is requested without waiting for its callbacks. A blocking
  native cancel call cannot delay the `timeout` result or the shutdown drain.
  The gate also waits for those callbacks, and their failures are written to
  stderr by HRESULT only.
- Closing stdin requests cancellation, waits up to the shutdown drain, then
  exits with code 0. Work that ignores cancellation is abandoned without a
  result when the process exits. A request still queued when stdin closes may
  report `shutting_down` without reaching the engine.
- Exit code 2 means stdout closed, and 71 means stdio isolation failed at
  startup. Treat any other exit as a crash.
- The Gateway owner stops work reliably by terminating the helper process it
  started. Do not treat a cancellation request as proof that work stopped.

### Limits

| Environment variable | Default |
|---|---|
| `OPENCLAW_WINDOWS_AI_HELPER_DEFAULT_DEADLINE_MS` | 600000 (cold initialization can take several minutes) |
| `OPENCLAW_WINDOWS_AI_HELPER_MAX_DEADLINE_MS` | 1800000 |
| `OPENCLAW_WINDOWS_AI_HELPER_MAX_REQUEST_CHARS` | 4194304 |
| `OPENCLAW_WINDOWS_AI_HELPER_SHUTDOWN_DRAIN_MS` | 5000 |

Invalid or non-positive values fall back to the defaults. The default deadline
is capped at the maximum. Prompt and system bounds follow the SDK's 1 MiB UTF-8
moderation limit.

## Not yet proven

The helper has passed protocol tests with a fake engine and status smoke runs on
a host without the Aion framework. It has not been tested with the following:

- the installed Aion framework MSIX, model load, NPU execution provider
  acquisition, or text generation
- real HRESULT values for each failure, and native cancellation behavior
- the self-contained Windows App SDK auto-initializer combined with the
  dynamic dependencies
- console (character device) handles instead of pipes
- whether the framework package probes made by `status` can block on the read
  loop; the engine's lock change is reviewed in source, not covered by a test
- a Gateway consumer
