namespace OpenClawTray.Chat;

public readonly record struct ChatMarkdownPreviewResult(
    string? Title,
    string? Description,
    Func<bool> IsCurrent);

/// <summary>Stable Markdown action delegates whose current targets can be refreshed each chat render.</summary>
internal sealed class ChatMarkdownLinkActionCallbacks
{
    private Func<Uri, bool>? _openInlineLink;
    private Func<bool>? _openExternally;
    private Func<Uri, CancellationToken, Task<ChatMarkdownPreviewResult?>>? _loadPreview;
    private Func<Uri, bool>? _canLoadPreview;
    private Action<string>? _retryLinkReader;
    private object? _previewSource;

    internal ChatMarkdownLinkActionCallbacks()
    {
        OpenInlineLink = DispatchOpenInlineLink;
        OpenExternally = DispatchOpenExternally;
        LoadPreview = DispatchLoadPreview;
        CanLoadPreview = DispatchCanLoadPreview;
        RetryLinkReader = DispatchRetryLinkReader;
    }

    internal Func<Uri, bool> OpenInlineLink { get; }
    internal Func<bool> OpenExternally { get; }
    internal Func<Uri, CancellationToken, Task<ChatMarkdownPreviewResult?>> LoadPreview { get; }
    internal Func<Uri, bool> CanLoadPreview { get; }
    internal Action<string> RetryLinkReader { get; }
    internal long PreviewSourceGeneration { get; private set; }
    internal event Action? PreviewSourceChanged;

    internal static bool OpenInlineOrFallback(
        Uri uri,
        Func<Uri, bool> openInline,
        Action<Uri> openExternal)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(openInline);
        ArgumentNullException.ThrowIfNull(openExternal);
        if (openInline(uri))
            return true;

        openExternal(uri);
        return false;
    }

    internal void Update(
        Func<Uri, bool>? openInlineLink,
        Func<bool>? openExternally,
        Func<Uri, CancellationToken, Task<ChatMarkdownPreviewResult?>>? loadPreview,
        Func<Uri, bool>? canLoadPreview,
        Action<string>? retryLinkReader,
        object? previewSource = null)
    {
        if (!Equals(_previewSource, previewSource))
        {
            _previewSource = previewSource;
            PreviewSourceGeneration++;
            PreviewSourceChanged?.Invoke();
        }
        _openInlineLink = openInlineLink;
        _openExternally = openExternally;
        _loadPreview = loadPreview;
        _canLoadPreview = canLoadPreview;
        _retryLinkReader = retryLinkReader;
    }

    private bool DispatchOpenInlineLink(Uri uri) => _openInlineLink?.Invoke(uri) == true;

    private bool DispatchOpenExternally() => _openExternally?.Invoke() == true;

    private Task<ChatMarkdownPreviewResult?> DispatchLoadPreview(
        Uri uri, CancellationToken cancellationToken) =>
        _loadPreview?.Invoke(uri, cancellationToken) ??
        Task.FromResult<ChatMarkdownPreviewResult?>(null);

    private bool DispatchCanLoadPreview(Uri uri) => _canLoadPreview?.Invoke(uri) == true;

    private void DispatchRetryLinkReader(string tabId) => _retryLinkReader?.Invoke(tabId);
}
