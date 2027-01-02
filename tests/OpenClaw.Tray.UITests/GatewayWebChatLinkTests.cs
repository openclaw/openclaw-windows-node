using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using OpenClaw.TestSupport;
using OpenClawTray.Helpers;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class GatewayWebChatLinkTests(UIThreadFixture ui)
{
    private const string Link = "https://link.example/page";
    private const string Mail = "mailto:user@link.example";
    private const string Phone = "tel:+15550100";
    private const string Credentialed = "https://user@link.example/";
    private const string UserDataFolderVariable = "WEBVIEW2_USER_DATA_FOLDER";
    private const string TimeoutVariable = "OPENCLAW_UI_WEB_CHAT_TIMEOUT_SECONDS";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable(TimeoutVariable), out var seconds) && seconds > 0 ? seconds : 120);

    // The click handling of the Gateway's ui/src/app/native-link-routing.ts.
    private const string GatewayPage = """
        <!doctype html><style>a { position: absolute; left: 10px; width: 200px; height: 30px }</style>
        <a style="top: 10px" target="_blank" rel="noreferrer" href="https://link.example/page">web</a>
        <a style="top: 60px" href="mailto:user@link.example">mail</a>
        <a style="top: 110px" href="tel:+15550100">phone</a>
        <a style="top: 160px" target="_blank" href="https://user@link.example/">link with a user name</a>
        <div id="row"><a style="top: 210px" target="_blank" href="https://link.example/page">link in a row with its own menu</a></div>
        <script>
        const external = new URLSearchParams(location.search).get("external") === "on";
        const handler = window.webkit?.messageHandlers?.openclawLink;
        function post(url) {
          try { handler.postMessage({ type: "open-link", url, target: "external" }); return true; }
          catch { return false; }
        }
        addEventListener("click", event => {
          const url = event.target.closest("a")?.href;
          if (url && (external || !url.startsWith("http")) && post(url)) event.preventDefault();
        });
        if (handler) document.addEventListener("contextmenu", event => {
          if (event.defaultPrevented || !event.target.closest("a")?.href.startsWith("http")) return;
          event.preventDefault();
          event.stopPropagation();
          window.chrome.webview.postMessage({ menu: "bridge" });
        }, true);
        row.addEventListener("contextmenu", event => {
          if (event.defaultPrevented) return;
          event.preventDefault();
          window.chrome.webview.postMessage({ menu: "row" });
        });
        </script>
        """;

    private const string FramePage = """
        <!doctype html><script>
        window.chrome.webview.postMessage("https://link.example/frame");
        parent.postMessage(typeof window.webkit?.messageHandlers?.openclawLink, "*");
        </script>
        """;

    [Theory]
    [InlineData("on", 20, "launch:" + Link)]
    [InlineData("off", 20, "window:" + Link)]
    [InlineData("on", 70, "scheme:" + Mail)]
    [InlineData("off", 70, "scheme:" + Mail)]
    [InlineData("on", 120, "scheme:" + Phone)]
    [InlineData("off", 120, "scheme:" + Phone)]
    [InlineData("on", 170, "window:" + Credentialed)]
    public Task Click_LeavesOpenClawOnlyForWebLinksWithTheSettingOn(string external, int y, string expected) =>
        WithWebChatAsync(async (core, outcomes) =>
        {
            await NavigateAsync(core, $"https://gateway.example/index.html?external={external}");
            await ClickAsync(core, y);
            Assert.Equal(expected, await outcomes.ReadAsync().AsTask().WaitAsync(Timeout));
            await core.ExecuteScriptAsync("0");
            Assert.False(outcomes.TryRead(out var extra), extra);
        });

    // Dashboard widgets call the bridge directly, with no link for WebView2 to open if it throws.
    [Theory]
    [InlineData(Credentialed, 0)]
    [InlineData(Link + "#{", 2730)]
    [InlineData("https://link.example/50%-off", 0)]
    [InlineData("https://xn--fa-hia.example/", 0)]
    [InlineData("https://docs+preview.example/", 0)]
    public Task Bridge_OpensLinksWindowsMayRefuseInAWindow(string address, int padding) =>
        WithWebChatAsync(async (core, outcomes) =>
        {
            var url = address + new string('a', padding);
            await NavigateAsync(core, "https://gateway.example/index.html");
            await core.ExecuteScriptAsync($"handler.postMessage({{ type: 'open-link', url: '{url}', target: 'external' }})");
            Assert.Equal("window:" + url, await outcomes.ReadAsync().AsTask().WaitAsync(Timeout));
        });

    [Theory]
    [InlineData("on", 20, "webview menu")]
    [InlineData("off", 20, "webview menu")]
    [InlineData("on", 220, """{"menu":"row"}""")]
    [InlineData("off", 220, """{"menu":"row"}""")]
    public Task RightClick_KeepsTheMenuShownWithoutTheBridge(string external, int y, string expected) =>
        WithWebChatAsync(async (core, outcomes) =>
        {
            await NavigateAsync(core, $"https://gateway.example/index.html?external={external}");
            await ClickAsync(core, y, "right");
            Assert.Equal(expected, await outcomes.ReadAsync().AsTask().WaitAsync(Timeout));
            Assert.False(outcomes.TryRead(out var extra), extra);
        });

    [Theory]
    [InlineData("https://foreign.example/index.html", Link)]
    [InlineData("https://gateway.example/index.html", "https://user@link.example/")]
    [InlineData("https://gateway.example/index.html", "file:///C:/Windows/System32/calc.exe")]
    public Task Message_FromAnotherOriginOrWithARejectedUrlLaunchesNothing(string page, string url) =>
        WithWebChatAsync(async (core, outcomes) =>
        {
            await NavigateAsync(core, page);
            var received = new TaskCompletionSource();
            core.WebMessageReceived += (_, _) => received.TrySetResult();
            await core.ExecuteScriptAsync(
                $"window.chrome.webview.postMessage('{url}')");
            await received.Task.WaitAsync(Timeout);
            Assert.False(outcomes.TryRead(out var launched), launched);
        });

    [Theory]
    [InlineData("https://gateway.example/frame.html")]
    [InlineData("https://foreign.example/frame.html")]
    public Task Message_FromAChildFrameLaunchesNothing(string frame) =>
        WithWebChatAsync(async (core, outcomes) =>
        {
            await NavigateAsync(core, "https://gateway.example/index.html?external=on");
            Assert.Equal("undefined", await EvaluateAsync(core, $$"""
                new Promise(resolve => {
                  addEventListener("message", event => resolve(event.data));
                  const frame = document.createElement("iframe");
                  frame.src = "{{frame}}";
                  frame.style = "position: absolute; top: 260px";
                  document.body.append(frame);
                })
                """));
            await ClickAsync(core, 20);
            Assert.Equal("launch:" + Link, await outcomes.ReadAsync().AsTask().WaitAsync(Timeout));
        });

    private Task WithWebChatAsync(Func<CoreWebView2, ChannelReader<string>, Task> test) => ui.RunOnUIAsync(async () =>
    {
        using var pages = new TempDirectory();
        File.WriteAllText(Path.Combine(pages.Path, "index.html"), GatewayPage);
        File.WriteAllText(Path.Combine(pages.Path, "frame.html"), FramePage);
        var webView = new WebView2 { Width = 400, Height = 300 };
        ui.Container.Children.Add(webView);
        var userDataFolder = Environment.GetEnvironmentVariable(UserDataFolderVariable);
        try
        {
            await GatewayChatHelper.InitializeWebView2Async(webView).WaitAsync(Timeout);
            var core = webView.CoreWebView2;
            foreach (var host in new[] { "gateway.example", "foreign.example" })
                core.SetVirtualHostNameToFolderMapping(host, pages.Path, CoreWebView2HostResourceAccessKind.Allow);
            var outcomes = Channel.CreateUnbounded<string>();
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                outcomes.Writer.TryWrite("window:" + args.Uri);
            };
            core.NavigationStarting += (_, args) =>
            {
                if (args.Uri.StartsWith("http", StringComparison.Ordinal))
                    return;
                args.Cancel = true;
                outcomes.Writer.TryWrite("scheme:" + args.Uri);
            };
            core.ContextMenuRequested += (_, args) =>
            {
                args.Handled = true;
                outcomes.Writer.TryWrite("webview menu");
            };
            core.WebMessageReceived += (_, args) =>
            {
                if (args.WebMessageAsJson.StartsWith('{'))
                    outcomes.Writer.TryWrite(args.WebMessageAsJson);
            };
            GatewayChatHelper.HandleExternalLinks(core, () => "https://gateway.example/?token=synthetic", uri =>
            {
                outcomes.Writer.TryWrite("launch:" + uri.AbsoluteUri);
                return Task.CompletedTask;
            });
            await test(core, outcomes.Reader);
        }
        finally
        {
            Environment.SetEnvironmentVariable(UserDataFolderVariable, userDataFolder);
            ui.Container.Children.Remove(webView);
            webView.Close();
        }
    });

    private static async Task NavigateAsync(CoreWebView2 core, string url)
    {
        var completed = new TaskCompletionSource<bool>();
        void OnCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args) =>
            completed.TrySetResult(args.IsSuccess);
        core.NavigationCompleted += OnCompleted;
        core.Navigate(url);
        Assert.True(await completed.Task.WaitAsync(Timeout), $"Could not load {url}");
        core.NavigationCompleted -= OnCompleted;
    }

    private static async Task<string?> EvaluateAsync(CoreWebView2 core, string promise)
    {
        var response = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression = promise, awaitPromise = true, returnByValue = true }))
            .AsTask().WaitAsync(Timeout);
        using var document = JsonDocument.Parse(response);
        return document.RootElement.GetProperty("result").GetProperty("value").GetString();
    }

    private static async Task ClickAsync(CoreWebView2 core, int y, string button = "left")
    {
        // Chromium discards input sent before a page's first paint.
        Assert.Equal("painted", await EvaluateAsync(core, """
            new Promise(resolve => new PerformanceObserver(() => resolve("painted"))
              .observe({ type: "paint", buffered: true }))
            """));
        foreach (var (type, buttons) in new[] { ("mousePressed", button == "left" ? 1 : 2), ("mouseReleased", 0) })
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                $$"""{"type":"{{type}}","x":40,"y":{{y}},"button":"{{button}}","buttons":{{buttons}},"clickCount":1}""")
                .AsTask().WaitAsync(Timeout);
    }
}
