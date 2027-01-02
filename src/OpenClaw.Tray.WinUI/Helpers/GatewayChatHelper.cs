using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using OpenClaw.Shared;
using OpenClawTray.Chat;
using OpenClawTray.Services;

namespace OpenClawTray.Helpers;

/// <summary>
/// URL construction and WebView2 initialization for Workspace's optional
/// Gateway Chat renderer. Native chat uses the Reactor host instead.
/// </summary>
public static class GatewayChatHelper
{
    private static readonly string s_userDataFolder = Path.Combine(
        AppIdentity.ResolveLocalDataDirectory(), "WebView2");

    private const string LinkBridgeScript = """
        if (window === window.top) {
          (window.webkit ??= {}).messageHandlers ??= {};
          window.webkit.messageHandlers.openclawLink = {
            postMessage(message) {
              // Throwing leaves the click to WebView2. Do that for every link Companion would refuse.
              const url = new URL(message.url);
              if (!/^https?:$/.test(url.protocol) || url.username || url.password || url.href.length > 8192)
                throw new TypeError("Unsupported link");
              window.chrome.webview.postMessage(url.href);
            }
          };
          addEventListener("contextmenu", event => {
            // Only the page's bridge link menu reads this on document. Skipping it keeps WebView2's menu and the page's others.
            Object.defineProperty(event, "defaultPrevented", { value: true, configurable: true });
            document.documentElement.addEventListener("contextmenu", () => delete event.defaultPrevented, { capture: true, once: true });
          }, true);
        }
        """;

    /// <summary>
    /// Build the HTTP(S) chat URL from a WebSocket gateway URL.
    /// Delegates to <see cref="GatewayChatUrlBuilder"/>; kept here so the
    /// Workspace callsite reports the builder's actionable error.
    /// </summary>
    public static bool TryBuildChatUrl(
        string gatewayUrl,
        string token,
        out string url,
        out string errorMessage,
        string? sessionKey = null)
        => GatewayChatUrlBuilder.TryBuildChatUrl(gatewayUrl, token, out url, out errorMessage, sessionKey);

    /// <summary>
    /// Initialize a WebView2 control with standard settings for gateway chat.
    /// </summary>
    public static async Task InitializeWebView2Async(WebView2 webView)
    {
        Directory.CreateDirectory(s_userDataFolder);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", s_userDataFolder);

        await webView.EnsureCoreWebView2Async();

        webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        webView.CoreWebView2.Settings.IsZoomControlEnabled = true;
        webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
        webView.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
        webView.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(LinkBridgeScript);
    }

    /// <summary>Launches links the current Gateway page asks to open outside OpenClaw.</summary>
    internal static void HandleExternalLinks(CoreWebView2 core, Func<string?> chatUrl, Func<Uri, Task> launch) =>
        core.WebMessageReceived += (sender, args) =>
        {
            // The page also posts objects here, such as "ready". Only the bridge posts a string.
            if (!args.WebMessageAsJson.StartsWith('"')) return;
            if (ChatBrowserNavigationPolicy.WebChatLink(args.Source, chatUrl(), args.TryGetWebMessageAsString()) is { } uri)
                _ = launch(uri);
            else
                Logger.Warn("Web chat link request refused.");
        };
}
