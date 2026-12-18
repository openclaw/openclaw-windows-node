// Formats admission failures for both setup and Settings with the caller's resource context.
// Usage: LocalAiDiskSpaceText.Format(shortage, SetupLocalization.Format);
using OpenClaw.Shared.Inference;

namespace OpenClaw.SetupEngine.UI;

/// <summary>Localizes the required free space for each destination that is short.</summary>
public static class LocalAiDiskSpaceText
{
    /// <summary>Formats a shared budget once, or each affected split volume independently.</summary>
    public static string Format(LocalAiDiskShortage shortage, Func<string, object?[], string> format)
    {
        string Amount(long bytes) => format("LocalAi_Reason_GigabytesFormat", [LocalAiDiskShortage.GiB(bytes)]);
        return shortage switch
        {
            { SharedBytes: > 0 } => format("LocalAi_Reason_SharedDiskSpace", [Amount(shortage.SharedBytes)]),
            { RuntimeBytes: > 0, ModelCacheBytes: > 0 } => format("LocalAi_Reason_BothDiskSpace",
                [Amount(shortage.RuntimeBytes), Amount(shortage.ModelCacheBytes)]),
            { RuntimeBytes: > 0 } => format("LocalAi_Reason_InsufficientDiskSpace_Runtime", [Amount(shortage.RuntimeBytes)]),
            _ => format("LocalAi_Reason_InsufficientDiskSpace_ModelCache", [Amount(shortage.ModelCacheBytes)]),
        };
    }
}
