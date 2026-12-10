// Classifies installed Gateway CLI validation reports for setup and runtime publication.
// Usage: LocalAiGatewayValidation.IsSchemaRejection(result.StandardOutput) permits
// legacy metadata only after the producer confirms that its schema check ran and failed.
using System.Text.Json;

namespace OpenClaw.Connection.LocalAi;

/// <summary>Interprets the Gateway's structured dry-run report without inferring support from exit codes.</summary>
public static class LocalAiGatewayValidation
{
    private const int MaximumReportChars = 64 * 1024;

    /// <summary>True only for a completed schema check whose reported errors are all schema rejections.</summary>
    public static bool IsSchemaRejection(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return false;
        // Older Gateways can print notes before the indented JSON report.
        int lineStart = stdout.LastIndexOf("\n{", StringComparison.Ordinal);
        int start = lineStart >= 0 ? lineStart + 1 : stdout.StartsWith('{') ? 0 : -1;
        if (start < 0 || stdout.Length - start > MaximumReportChars)
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout.AsMemory(start));
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False &&
                root.TryGetProperty("checks", out JsonElement checks) && checks.ValueKind == JsonValueKind.Object &&
                checks.TryGetProperty("schema", out JsonElement schemaChecked) &&
                schemaChecked.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array &&
                errors.GetArrayLength() > 0 &&
                errors.EnumerateArray().All(error =>
                    error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("kind", out JsonElement kind) &&
                    kind.ValueKind == JsonValueKind.String &&
                    kind.ValueEquals("schema"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
