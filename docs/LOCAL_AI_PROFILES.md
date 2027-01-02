# Managed Local AI profiles

This guide covers Companion's managed Local AI installer, which downloads and
supervises a verified native llama-server on this PC. Its requirements do not
apply to every local model provider you can configure on a Gateway.

## Managed setup requirements

| Component | Managed support |
| --- | --- |
| Windows architecture | A cataloged native runtime for x64 or ARM64, with a model profile offered for that architecture. Some profiles, including experimental Bonsai 2, are x64-only. |
| GPU and driver | A compatible NVIDIA GPU with a working driver that exposes the required CUDA capability. Having an NVIDIA GPU alone does not guarantee that a model fits. |
| Intel Arc, AMD and other non-NVIDIA GPUs | Not supported by this managed setup. Installing an NVIDIA driver does not add support for these GPUs. |
| CPU-only or Vulkan execution | No managed fallback is provided. |
| Memory and disk | Enough GPU memory, system RAM and installation space for the selected model and context profile. These requirements vary by profile; the Bonsai figures below are not universal Local AI minimums. |

### Understanding an unavailable result

Open **See why** on the Local AI page or in setup for the reason. The hardware
check reads the NVIDIA CUDA driver, not a complete inventory of graphics cards.
No NVIDIA GPU reported by that check does not mean it identified Intel Arc,
or that installing a driver will make a non-NVIDIA GPU compatible.

If the PC only has Intel Arc or other non-NVIDIA graphics, managed setup is
unavailable by design. If it also has an NVIDIA GPU, check that GPU's driver
and try setup again. A failed or incomplete probe is different from unsupported
hardware: when Companion cannot read required GPU, memory or disk facts, it
keeps **Recheck** available rather than treating the result as definitive.
Resolve the reported problem and recheck; memory or disk shortages need the
specific resources named by the explanation.

## Installing managed Local AI

1. During Companion setup, use the managed **Local AI** choice on the AI setup
   page when it is offered. Review the model, downloads and any required consent
   before installing. An unavailable choice does not block using a separately
   configured provider.
2. After setup, open **Settings > Local AI**. When setup is available and no
   model is installed, **Retry setup or download** opens the appropriate setup
   flow for the app-managed Gateway. If no suitable managed Gateway can be
   identified, Companion opens full setup or asks you to review Connection
   settings instead of configuring an unrelated Gateway.
3. After installation, the Local AI page shows the runtime, model and Gateway
   connection state. Use its existing Start, Stop and repair actions as needed;
   follow any **Use Local AI** guidance to select it for a native Gateway.
   **Requirements and setup** stays available even when managed setup is not.

The installer supplies its pinned runtime dependencies. This guide does not
require a separate CUDA Toolkit installation.

## Separately configured local providers

LM Studio or Ollama can be configured as providers on the Gateway independently
of Companion's managed installer, using the setup options exposed by that
Gateway. Install and configure the provider separately, load a model supported
by that provider, and follow its Gateway connection instructions. Each provider
has its own operating-system, hardware, driver and model requirements. Check
those requirements for your exact GPU; neither provider nor a manually launched
llama-server is a guaranteed Intel Arc fix. This guide does not qualify those
combinations or change managed Local AI eligibility.

Gateway provider configuration is also distinct from **Share Windows Ollama**,
the optional node capability on the Permissions page. Enabling sharing does not
install managed Local AI or configure a Gateway model provider. See
[Local AI provider versus shared Windows Ollama](OPERATOR_NODE_CONCEPTS.md#local-ai-provider-versus-shared-windows-ollama).

## How managed profiles are selected

The Local AI page and setup wizard use the shared inference catalog. Selection
tries models in recommendation order, then context and KV-cache profiles in
quality order. Qwen4 35B-A3B is preferred when it fits, then Inkling 2 Mini
(UD-Q4_K_XL), then Qwen3.8 27B. A smaller
selection is explained in both surfaces; a failed preferred profile does not
make Local AI unavailable when another supported profile fits.

`LocalManagedInferenceProfile` binds a model, its runtime family, launch recipe,
GPU vendor and memory requirement, system RAM floor, and free-disk floor. NVIDIA
CUDA facts determine GPU capacity. Low free GPU memory reports a busy GPU on RTX
Spark only, because other cards already report less free than total memory when
idle. It never causes an automatic model downgrade. Unknown required facts remain
retryable.
Existing installed receipts do not require download space again. Explicit model
requests and installed receipts are not silently switched to another model.
RTX Spark uses a per-SKU table instead, which recommends Qwen4 35B-A3B on the 48,
64 and 128 GB SKUs and [Inkling 2 Mini](#inkling-2-mini-profiles) on the 32 GB
SKU. The 64 and 128 GB SKUs run NVIDIA's RTX Spark recipe for Qwen4: 763,904
context tokens with F16 KV and a 1,024-token batch and micro-batch. That recipe
needs 47.27 GiB of GPU memory, more than a 48 GB SKU shows (about 45.25 GiB), so
the 48 GB SKU runs 262,144 context tokens.

## Changing the model

The Local AI page changes the installed model in place, without the setup
wizard. Its list shows the installed model and every catalog model this PC can
be offered. The optional custom field accepts a public, non-gated, single-file
GGUF from Hugging Face: `owner/repo`, `owner/repo:Q4_K_M`,
`owner/repo/path/file.gguf`, or a `huggingface.co` / `hf.co` link.

A custom reference is pinned to the commit revision and its Git LFS SHA-256 and
size. Its block count, KV heads, head size, and trained context are read from
the GGUF header, without downloading the weights. The same capacity rules then
select catalog context tiers up to the trained context, with F16 before Q8_0. A
custom model runs on the generic llama.cpp runtime with no speculative draft. It
is stored as a schema-6 receipt that carries the recipe. When a model looks too
large for GPU memory, the page asks before switching.

The new weights are downloaded and verified while the current model keeps
serving. The runtime then withdraws the old Gateway route, saves the new
receipt, and restarts if it was running. If the new model does not start,
whether the start fails or throws, the previous receipt is restored and
restarted. Earlier weights stay in the shared Hugging Face cache, so switching
back only verifies them.

With a native Gateway, the ownership receipt (`gateway-binding.json`) records
the previous model, the installation receipt is saved, and the record is
cleared, all under one ownership-receipt lock. A record left on disk means the
switch was interrupted; the runtime's next load of the installation receipt
settles it, under that lock, to whichever model the receipt names. Setup's
ownership check never settles it: it reports the ownership as unavailable
until the runtime does.

The Models page changes Local AI's fallback only on the Gateway Local AI
is bound to. On any other Gateway it writes that Gateway's default and leaves
Local AI alone. Models whose provider still needs sign-in are listed but cannot
be made the default.

## Qwen4 35B-A3B profile

The default profile uses ggml-org's **Qwen4 35B-A3B Q4_K_M** GGUF, published
as three splits, with its separately published Q4_0 MTP head and Q8_0 vision
projector, so it can read images. The first split
holds only metadata. The second includes an 11.5 GB n-gram embedding table.
llama-server keeps that table in mapped CPU memory and reads the rows it needs
from disk, so GPU accounting leaves it out: the GPU-resident weights are about
23.1 GB. All splits must sit side by side under their original names in the
Hugging Face cache, or Local AI refuses to start.

Releases v2026.12.11 to v2026.12.14 installed this model with the Q8_0 MTP
head. An installation made by one of them keeps that head and keeps starting
after an update. It moves to the Q4_0 head only when the model is uninstalled
and installed again.

The recipe uses MTP with two draft tokens, a 2,048-token micro-batch, backend
sampling and one parallel request, as NVIDIA's Windows recipe for the RTX 5090
does. A 32 GB GPU gets that recipe's 196,608 context tokens with F16 KV; 24 GB
GPUs get [Inkling 2 Mini (UD-Q4_K_XL)](#inkling-2-mini-profiles) instead, because
even the smallest profile needs more than 24 GiB. Its
workspace reserves come from peak memory measured on an RTX PRO 6000 with
llama.cpp b13171 and the vision projector loaded, answering an image request and
then filling each context:

| Profile | Measured peak | Required |
| --- | --- | --- |
| 262,144, F16 KV | 31,867 MiB | 34,298 MiB |
| 196,608, F16 KV | 29,763 MiB | 30,330 MiB |
| 131,072, F16 KV | 27,579 MiB | 28,154 MiB |
| 131,072, Q8_0 KV | 26,285 MiB | 26,834 MiB |
| 65,536, F16 KV | 25,591 MiB | 26,234 MiB |
| 65,536, Q8_0 KV | 24,867 MiB | 25,574 MiB |

An idle RTX 5090 reports about 30,930 MiB free of 32,607 MiB, so 196,608 tokens
fit it. Profiles are picked by total memory, so the 262,144 requirement is kept
above a 32 GB card's total: its measured peak is more than that card has free.

The download is about 34.6 GB, plus an 11 MB compatibility copy of the first
split. Setup asks for 34 GiB free for the Hugging Face cache and about 2 GiB for the
runtime and that copy, or 36 GiB when they share a volume. Without that space, a
discrete GPU is offered the next model whose download fits: Inkling 2 Mini
(UD-Q4_K_XL), then Qwen3.8 27B. An RTX Spark is offered its former
recommendation only if that model's download fits; otherwise setup reports the
disk shortage for Qwen4.

Qwen4's chat template accepts only the Off, Low, High and XHigh efforts. The
Gateway hides Minimal, and Medium, the default level, sends High.

Two more Qwen4 recipes follow NVIDIA's Windows llama.cpp recipes. Both use
unsloth's weights in two splits with the MTP head embedded, the F16 vision
projector, three draft tokens and backend sampling:

- **Qwen4 35B-A3B (UD-Q4_K_M)**, the RTX PRO 6000 recipe, runs the model's full
  trained context of 1,048,576 tokens with F16 KV. It is the default on any GPU
  with at least 60,802 MiB of total memory, and model pickers list it only
  there. Its measured peak on an RTX PRO 6000 is 59,970 MiB. Setup asks for
  58 GiB free when the runtime and cache share a volume; with less, the card
  takes the ggml-org recipe.
- **Qwen4 35B-A3B (UD-IQ4_XS)**, the 24 GB GeForce RTX recipe, runs 93,184
  tokens with Q8_0 KV, batch 1,024 and micro-batch 512. It is an option on
  24 GB GPUs, never a default, listed only where Q4_K_M does not qualify and
  not on a 32 GB RTX Spark. It requires 23,279 MiB; its measured peak on an
  RTX 3090 is 22,800 MiB. Setup asks for 52 GiB free on a shared volume.

## Inkling 2 Mini profiles

Thinking Machines' Inkling 2 Mini is cataloged in two quantizations. Each
follows an NVIDIA RTX Spark llama.cpp recipe from
`NVIDIA/local-ai-inference-recipes`, under
`models/thinkingmachines/inkling-2-mini/rtx-spark/windows/llama-cpp/`:
UD-IQ3_XXS from release v0.78 (commit `9ba35fd7`) and UD-Q4_K_XL from release
v0.77 (commit `2897ff7d`).

| Model | Recipe | Where it is offered |
| --- | --- | --- |
| Inkling 2 Mini (UD-IQ3_XXS) | [`16gb/iq3-xxs/vision-base`](https://github.com/NVIDIA/local-ai-inference-recipes/blob/9ba35fd7c76e1fcd09456fdd51e3ee9cd85f2e85/models/thinkingmachines/inkling-2-mini/rtx-spark/windows/llama-cpp/16gb/iq3-xxs/vision-base/recipe.yaml) (v0.78) | The default on the 32 GB RTX Spark and on discrete GPUs too small for UD-Q4_K_XL and the Qwen recipes (16 GB, and 20 GB cards such as the RTX 4000 Ada). Other models that qualify there stay in the list. |
| Inkling 2 Mini (UD-Q4_K_XL) | [`24gb/q4-k-xl/vision-base`](https://github.com/NVIDIA/local-ai-inference-recipes/blob/2897ff7dd5571ff20fa4fb083c8d31dad030376c/models/thinkingmachines/inkling-2-mini/rtx-spark/windows/llama-cpp/24gb/q4-k-xl/vision-base/recipe.yaml) (v0.77) | The default on 24 GB discrete GPUs (such as the RTX 4090), which cannot hold Qwen4 35B-A3B; Qwen3.8 27B, their earlier default, and the other models that qualify stay in the list. An additional choice on larger discrete GPUs and 48 GB or larger RTX Spark, where Qwen4 35B-A3B stays the default. |

Adding Inkling removes no model from the list: every model that qualifies on a
PC stays a choice. The list shows one Inkling 2 Mini choice per PC where it can:
where UD-Q4_K_XL fits, UD-IQ3_XXS is listed only when it is that PC's default or
its configured model. On the 32 GB RTX Spark, whose memory is shared with
Windows, UD-Q4_K_XL is not listed unless it is the configured model. Both models
include a vision projector. Both run the recipe's 131,072-token context with Q8_0
KV cache, and fall back to 65,536 tokens when GPU memory cannot hold the larger
context.

Setup checks the runtime directory selected by `--local-data-dir` or the
default local data directory when the option is omitted. It counts folders
on the same volume together, even when reached through different mount paths.
For mapped shares without a volume GUID, setup checks the final directory
reported by Windows. Unless both destinations have distinct volume GUIDs,
setup uses the shared budget so it cannot count the same free space twice.
On a shared volume, a fresh install needs 24 GiB free for UD-IQ3_XXS or 36 GiB
for UD-Q4_K_XL. On separate volumes, UD-IQ3_XXS needs 12 GiB in the Hugging Face
cache and 13 GiB on the runtime volume on x64 (12 GiB on ARM64). The runtime
volume holds the archives, extracted files and a copy of the weights.
UD-Q4_K_XL needs 18 GiB on each volume. A disk warning lists only the
destinations that are short. Each amount is the total free space required,
not the additional space to clear. Without enough space, a discrete GPU
is offered the next model in recommendation order
whose download fits; the 32 GB RTX Spark reports the disk shortage. A PC that
already has a qualifying model installed keeps it when setup runs again: a 24 GB
GPU set up with Qwen3.8 27B before Inkling became its default keeps Qwen3.8 27B.

The launch settings follow the recipes: batch and microbatch 512 for
UD-IQ3_XXS (its recipe sets no microbatch, so llama-server's default of 512
applies), batch and microbatch 256 for UD-Q4_K_XL, no saved-prompt cache,
backend sampling, and temperature 1 with top-p 1, top-k 0 and min-p 0.
UD-IQ3_XXS also limits each image to 256 tokens and keeps four context
checkpoints. The UD-Q4_K_XL recipe passes no checkpoint setting, which would
mean llama-server's default of 32 checkpoints held in system memory, so
Companion gives it a single checkpoint. Companion's own fixed settings
(all layers on the GPU, flash attention, no automatic fitting and the output
token limit) apply to every managed model.

The 131,072-token profile reserves 3 GiB of GPU memory beyond the weights and
the KV cache, and the 65,536-token profile reserves 2 GiB. Both models were
measured on a 48 GB RTX Spark (ARM64, driver 621.47, no display on that
memory) with the official b13075 runtime and Companion's own generated launch
settings (Q8_0 KV, one context checkpoint), as GPU memory in use above idle
(302 MiB) after a chat, image, 9K-token prompt and tool call:

| Model | Context | In use | Above idle | Over weights and KV cache | Reserve left |
| --- | --- | --- | --- | --- | --- |
| UD-Q4_K_XL (batch and microbatch 256) | 131,072 | 20,966 MiB | 20,664 MiB | 1.11 GB | 2.11 GB of 3 GiB |
| UD-IQ3_XXS (batch 512, microbatch 256) | 131,072 | 15,138 MiB | 14,836 MiB | 1.27 GB | 1.96 GB of 3 GiB |
| UD-IQ3_XXS (batch 512, microbatch 256) | 65,536 | 13,698 MiB | 13,396 MiB | 0.90 GB | 1.25 GB of 2 GiB |

So both reserves hold. The larger reserve keeps more room for a discrete GPU
that also drives the display, so a 16 GB card runs 65,536 tokens, while the
32 GB RTX Spark and 24 GB cards run 131,072.

Inkling 2 Mini runs on the same pinned llama.cpp runtime (b13171, CUDA 13.5) as
the other standard models, with the same driver check (CUDA 13 support). NVIDIA's
24 GB recipe names a b12949 preview build.

## Experimental Bonsai 2 profile

The Windows x64 profile uses **Bonsai 2 27B PTQ1_0**, derived from Qwen3.8, with
8,192 context tokens, F16 KV, 512 batch tokens, 128 microbatch tokens, and no
speculative decoding or vision projector. Its output limit is 2,048 tokens in
both the local server preset and Gateway provider definition. Other profiles
retain their existing 8,192 output limit.

The admission policy requires 16 GiB system RAM and 16 GiB free when the runtime
and model cache share a volume, or 8 GiB on each separate volume. The two reserves
cover the cached weights, a second compatibility copy, and runtime download/extraction.
Disk shortages offer Recheck in setup and the Local AI page after freeing space.
Existing installation repair does not require these download reserves. GPU accounting includes the 5,946,648,928-byte
weights, 512 MiB KV cache, and a provisional 1.5 GiB workspace allowance, about
7.54 GiB total. These are conservative product admission settings, not an
upstream performance guarantee. Real RTX 4060 peak-memory, long-prompt, and
complete tool-call round-trip proof remains required before removing the
experimental designation. The 8K context limits conversation and tool history.
There is no CPU, AMD, Vulkan, or Windows ARM64 Bonsai profile in this release.

### Verified sources (2026-10-12)

- [Official model and license](https://huggingface.co/prism-ml/Ternary-Bonsai-2-27B-gguf/tree/b072e1d3b35a0a630cece372c2127528e0994386): Apache-2.0. File `Ternary-Bonsai-2-27B-PTQ1_0.gguf`, SHA-256 `53107f530aa52eb00912263ab1ee29bd199261c87cd7b4ad4ca1318c1fe33ee3`. The immutable download served a GGUF byte range successfully.
- [PrismML runtime release](https://github.com/PrismML-Eng/llama.cpp/releases/tag/prism-b10772-e8fd209), commit `e8fd209c975c80aa7fb36a8423571ff3b1b7e955`: [MIT license](https://github.com/PrismML-Eng/llama.cpp/blob/e8fd209c975c80aa7fb36a8423571ff3b1b7e955/LICENSE). The CUDA 13.3 x64 runtime and dependency ZIPs were downloaded and their SHA-256 digests verified. `BonsaiRuntimeCatalog` also pins the extracted executable and DLL files.
- [Official setup reference](https://github.com/PrismML-Eng/Bonsai-demo): documents the custom ternary kernels and native Windows setup.

Stock llama.cpp cannot run these ternary weights. Catalog selection, installed
receipt validation, and setup reconciliation preserve the runtime-family
boundary. The existing artifact installer, lifecycle, health checks, and
Gateway connection owner are reused. No Gateway source port is required.
