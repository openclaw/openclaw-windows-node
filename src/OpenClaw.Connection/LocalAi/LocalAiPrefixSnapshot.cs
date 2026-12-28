// Request-side identity for a llama.cpp prefix snapshot. The caller supplies the verified
// installation, actual launch preset and authenticated Gateway binding, never request headers.
// TryIdentify has no I/O. Only its digests can leave the request lifetime.
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenClaw.Connection.LocalAi;

internal sealed record LocalAiPrefixSnapshot
{
    private const string FilePrefix = "openclaw-prefix-v1-";
    private LocalAiPrefixSnapshot(string gatewayNamespace, string fileName) =>
        (GatewayNamespace, FileName) = (gatewayNamespace, fileName);
    internal string GatewayNamespace { get; }
    internal string FileName { get; }

    internal static string LaunchIdentity(LocalAiInstallManifest manifest, LlamaServerRouterLaunchPlan plan) => Digest(new
    {
        manifest.RuntimeId,
        manifest.EngineVersion,
        manifest.Architecture,
        manifest.SelectedGpuId,
        RuntimeArtifacts = manifest.RuntimeAssets.Select(a => a.Sha256),
        Weights = manifest.ModelAsset.Sha256,
        AdditionalWeights = manifest.AdditionalModelAssetsOrEmpty.Select(a => a.Sha256),
        plan.ModelAlias,
        plan.PresetContent,
    });

    internal static LocalAiPrefixSnapshot? TryIdentify(string gatewayBinding, string launchIdentity,
        string managedModel, ReadOnlyMemory<byte> body)
    {
        if (string.IsNullOrWhiteSpace(gatewayBinding) || string.IsNullOrWhiteSpace(launchIdentity)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String ||
                model.GetString() != managedModel || !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array) return null;

            // Unknown options can change template rendering or slot selection. Bypass instead
            // of treating two such requests as identical. Generation limits do not change the prefix.
            foreach (var p in root.EnumerateObject())
                if (p.Name is not ("model" or "messages" or "tools" or "tool_choice" or "stream" or
                    "stream_options" or "temperature" or "top_p" or "max_tokens" or "max_completion_tokens")) return null;

            var prefix = new List<string>();
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("role", out var role) ||
                    role.ValueKind != JsonValueKind.String) return null;
                if (role.GetString() is not ("system" or "developer")) break;
                if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
                    message.EnumerateObject().Any(p => p.Name is not ("role" or "content"))) return null;
                prefix.Add(message.GetRawText());
            }
            if (prefix.Count == 0) return null;

            // Exact encoded data is intentionally conservative. Extra whitespace can cause a miss;
            // replacing, reordering or removing tools or prefix messages must never cause a hit.
            string? Option(string name) => root.TryGetProperty(name, out var value) ? value.GetRawText() : null;
            var scope = Digest(gatewayBinding);
            var key = Digest(new { scope, launchIdentity, managedModel, prefix, tools = Option("tools"), choice = Option("tool_choice") });
            return new(scope, $"{FilePrefix}{key}.bin");
        }
        // JsonDocument defers decoding some strings until GetString/GetRawText.
        // Invalid caller input belongs to the router, not the cache.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    internal static bool IsOwnedFile(string name) => name.Length == FilePrefix.Length + 64 + 4 &&
        name.StartsWith(FilePrefix, StringComparison.Ordinal) && name.EndsWith(".bin", StringComparison.Ordinal) &&
        name.AsSpan(FilePrefix.Length, 64).IndexOfAnyExcept("0123456789abcdef") < 0;
}
