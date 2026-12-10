// Prevents repeated chat preview requests for a failed link during one hover.
// Usage: suppress the target after a failed request and clear it when the pointer or source changes.
namespace OpenClawTray.Chat;

internal sealed class ChatMarkdownPreviewRetryGuard
{
    private Uri? _target;
    private object? _owner;
    private object? _previewSource;
    private long _previewSourceGeneration;

    internal bool ShouldSuppress(
        Uri target, object owner, object previewSource, long previewSourceGeneration) =>
        Equals(_target, target) &&
        ReferenceEquals(_owner, owner) &&
        ReferenceEquals(_previewSource, previewSource) &&
        _previewSourceGeneration == previewSourceGeneration;

    internal void Suppress(
        Uri target, object owner, object previewSource, long previewSourceGeneration)
    {
        _target = target;
        _owner = owner;
        _previewSource = previewSource;
        _previewSourceGeneration = previewSourceGeneration;
    }

    internal void Clear()
    {
        _target = null;
        _owner = null;
        _previewSource = null;
        _previewSourceGeneration = 0;
    }
}
