namespace OpenClaw.Tray.Tests;

public sealed class AccessibilityThemeResourceSourceTests
{
    [Fact]
    public void ConnectionGlanceButtons_RetainNativeContrastBordersAndForegroundStates()
    {
        // Retire when mounted high-contrast interaction proof covers the pill content and border.
        var source = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", "ConnectionPage.xaml.cs");
        var start = source.IndexOf("private FrameworkElement BuildGlanceChip(", StringComparison.Ordinal);
        var end = source.IndexOf("private void ApplyOperatorCard(", start, StringComparison.Ordinal);
        var factory = source[start..end];
        var buttonBranch = factory[..factory.IndexOf("\n        else", StringComparison.Ordinal)];
        Assert.DoesNotContain("BorderThickness =", buttonBranch);
        Assert.DoesNotContain("Resources[stylePrefix + \"IconStyle\"]", buttonBranch);
        Assert.DoesNotContain("Resources[stylePrefix + \"TextStyle\"]", buttonBranch);
        Assert.DoesNotContain("Foreground =", buttonBranch);
    }

    [Fact]
    public void MainWindowShells_PreserveMicaAndHighContrastChatResources()
    {
        // Retirement: replace when production window shells can be mounted in native tests.
        var settings = System.Xml.Linq.XElement.Parse(ReadSource("src", "OpenClaw.Tray.WinUI", "Controls", "SettingsShellView.xaml"));
        var workspace = System.Xml.Linq.XElement.Parse(ReadSource("src", "OpenClaw.Tray.WinUI", "Windows", "WorkspaceWindow.xaml"));
        var resources = System.Xml.Linq.XElement.Parse(ReadSource("src", "OpenClaw.Tray.WinUI", "Themes", "ChatResources.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        // The one Mica backdrop and title bar belong to the Workspace window; the embedded Settings view owns neither.
        Assert.Single(workspace.Descendants(), element => element.Name.LocalName == "MicaBackdrop");
        Assert.DoesNotContain(settings.Descendants(), element => element.Name.LocalName == "MicaBackdrop");
        Assert.DoesNotContain(settings.Descendants(), element => element.Name.LocalName == "TitleBar");
        var title = workspace.Descendants().Single(element =>
            (string?)element.Attribute(x + "Name") == "WorkspaceTitleBar");
        Assert.Null(title.Attribute("Background"));
        // The embedded Settings view paints no content layer of its own. Its only reference to the brush is the
        // zero-size, raw-view probe that rebinds the NavigationView's layer after theme changes.
        var contentBrushUsers = settings.Descendants().Where(element =>
            (string?)element.Attribute("Background") == "{ThemeResource NavigationViewContentBackground}").ToList();
        var probe = Assert.Single(contentBrushUsers);
        Assert.Equal("ContentSurfaceSource", (string?)probe.Attribute(x + "Name"));
        Assert.Equal("0", (string?)probe.Attribute("Width"));
        Assert.Equal("0", (string?)probe.Attribute("Height"));
        Assert.Equal("False", (string?)probe.Attribute("IsHitTestVisible"));
        foreach (var theme in resources.Elements().Single(element =>
            element.Name.LocalName == "ResourceDictionary.ThemeDictionaries").Elements())
        {
            var canvas = theme.Elements().Single(element => (string?)element.Attribute(x + "Key") == "ChatCanvasBrush");
            var highContrast = (string?)theme.Attribute(x + "Key") == "HighContrast";
            Assert.Equal(highContrast ? "{ThemeResource SystemColorWindowColor}" : "Transparent",
                (string?)canvas.Attribute("Color"));
            foreach (var (key, nativeColor) in new Dictionary<string, string>
            {
                ["ChatComposerBrush"] = "CardBackgroundFillColorDefault",
                ["ChatCardBrush"] = "CardBackgroundFillColorDefault",
                // Session details floats over transcript text, so its surface must stay opaque.
                ["ChatSessionDetailsSurfaceBrush"] = "SolidBackgroundFillColorQuarternary",
                ["ChatStrokeBrush"] = "ControlStrokeColorDefault",
                ["ChatQuestionCardStrokeBrush"] = "ControlStrokeColorDefault",
                ["ChatTextBrush"] = "TextFillColorPrimary",
                ["ChatStrongTextBrush"] = "TextFillColorPrimary",
                ["ChatSecondaryTextBrush"] = "TextFillColorSecondary",
                ["ChatQuestionOptionBrush"] = "ControlFillColorDefault",
                ["ChatQuestionOptionHoverBrush"] = "ControlFillColorSecondary"
            })
            {
                var brush = theme.Elements().Single(element => (string?)element.Attribute(x + "Key") == key);
                var systemColor = key is "ChatComposerBrush" or "ChatCardBrush" or "ChatSessionDetailsSurfaceBrush" or
                    "ChatQuestionOptionBrush" or "ChatQuestionOptionHoverBrush"
                    ? "SystemColorWindowColor" : "SystemColorWindowTextColor";
                Assert.Equal($"{{ThemeResource {(highContrast ? systemColor : nativeColor)}}}",
                    (string?)brush.Attribute("Color"));
            }
        }
    }

    [Theory]
    [InlineData("Default", "SystemAccentColorLight2", "0.12")]
    [InlineData("Light", "SystemAccentColorDark1", "0.08")]
    [InlineData("HighContrast", "SystemColorWindowTextColor", null)]
    public void ChatInteractions_UseNativeAccentAndContrastResources(string themeName, string accent, string? selectedOpacity)
    {
        var resources = System.Xml.Linq.XElement.Parse(ReadSource("src", "OpenClaw.Tray.WinUI", "Themes", "ChatResources.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var theme = resources.Descendants().Single(element =>
            element.Name.LocalName == "ResourceDictionary" && (string?)element.Attribute(x + "Key") == themeName);
        var highContrast = themeName == "HighContrast";
        foreach (var (key, color) in new Dictionary<string, string>
        {
            ["ChatClawBrush"] = accent,
            ["ChatQuestionSelectedBrush"] = highContrast ? "SystemColorWindowColor" : accent,
            ["ChatQuestionSelectedStrokeBrush"] = highContrast ? "SystemColorHighlightColor" : accent
        })
        {
            var brush = theme.Elements().Single(element => (string?)element.Attribute(x + "Key") == key);
            Assert.Equal($"{{ThemeResource {color}}}", (string?)brush.Attribute("Color"));
            if (key == "ChatQuestionSelectedBrush")
                Assert.Equal(selectedOpacity, (string?)brush.Attribute("Opacity"));
        }
        var submit = resources.Elements().Single(element => (string?)element.Attribute(x + "Key") == "ChatQuestionSubmitStyle");
        Assert.Contains(submit.Elements(), setter =>
            (string?)setter.Attribute("Property") == "Background" &&
            (string?)setter.Attribute("Value") == "{ThemeResource AccentFillColorDefaultBrush}");
        Assert.Contains(submit.Elements(), setter =>
            (string?)setter.Attribute("Property") == "Foreground" &&
            (string?)setter.Attribute("Value") == "{ThemeResource TextOnAccentFillColorPrimaryBrush}");
    }

    [Fact]
    public void TrayThemeChanges_AreOwnedByXamlResourcesInsteadOfAccessibilitySettings()
    {
        var connection = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", "ConnectionPage.xaml.cs");
        var connectionXaml = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", "ConnectionPage.xaml");
        var hub = ReadSource("src", "OpenClaw.Tray.WinUI", "Controls", "SettingsShellView.xaml.cs");
        var hubXaml = ReadSource("src", "OpenClaw.Tray.WinUI", "Controls", "SettingsShellView.xaml");
        var timeline = ReadSource("src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatTimeline.cs");
        var notices = ReadSource("src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatNotices.cs");
        var resources = ReadSource("src", "OpenClaw.Tray.WinUI", "App.xaml");

        Assert.DoesNotContain("AccessibilitySettings", connection);
        Assert.DoesNotContain("HighContrastChanged", connection);
        Assert.DoesNotContain("TrySubscribeAccessibilitySettings", connection);
        Assert.DoesNotContain("AccessibilitySettings", hub);
        Assert.DoesNotContain("HighContrastChanged", hub);
        Assert.DoesNotContain("AccessibilitySettings", timeline);
        Assert.DoesNotContain("TryDetectHighContrast", timeline);
        Assert.DoesNotContain("AccessibilitySettings", notices);

        Assert.Contains("ConnectionCapabilityPillActiveBorderStyle", connection);
        Assert.Contains("Theme.Ref(\"CardBackgroundFillColorDefaultBrush\")", timeline);
        Assert.Contains("Theme.Ref(\"ControlStrokeColorDefaultBrush\")", notices);
        Assert.Contains("ConnectionCapabilityPillSuccessBrush", connectionXaml);
        Assert.Contains("Source=\"{StaticResource Connection_Icon}\"", hubXaml);
        Assert.Contains("MicaBackdrop", ReadSource("src", "OpenClaw.Tray.WinUI", "Windows", "WorkspaceWindow.xaml"));
        Assert.Contains("new ImageIcon", hub);
        Assert.Contains("NavView.Resources[\"Agents_Icon\"]", hub);
        Assert.Contains("ApplyHighContrastFallbackIfNeeded", hub);
        Assert.Contains("HubNavigationUseHighContrastIcons", hub);
        Assert.Contains("SwapToFontIcons", hub);
        Assert.Contains("FluentIconCatalog.Build", hub);
        Assert.Contains("item == AgentsNavItem", hub);
        Assert.DoesNotContain("NavAdvanced", hub);
        Assert.DoesNotContain("content.Equals(\"Advanced\"", hub);
        Assert.Contains("return FluentIconCatalog.Build(\"\\uE700\", 20);", hub);
        Assert.DoesNotContain("<IconSourceElement", hubXaml);
        Assert.DoesNotContain("FontIconSource", hubXaml);
        var stateIconBlock = connection[
            connection.IndexOf("if (stateGlyph != null)", StringComparison.Ordinal)
            ..connection.IndexOf("content.Children.Add(stateIcon)", connection.IndexOf(
                "if (stateGlyph != null)", StringComparison.Ordinal), StringComparison.Ordinal)];
        Assert.Contains("Style = (Style)Resources[iconStyleKey]", stateIconBlock);
        Assert.DoesNotContain("Style = (Style)Resources[textStyleKey]", stateIconBlock);
        Assert.Contains("<ResourceDictionary x:Key=\"HighContrast\">", resources);
        Assert.Contains("SystemColorWindowColor", resources);
        Assert.Contains("SystemColorHighlightColor", resources);
        Assert.Contains("<x:Boolean x:Key=\"HubNavigationUseHighContrastIcons\">True</x:Boolean>", resources);
    }

    [Fact]
    public void SystemAndConnectionNavigationSvgIcons_HaveHighContrastGlyphFallbacks()
    {
        // Fixed-color SVGs are swapped for system-foreground glyphs in High Contrast; an unmapped tag
        // would silently render the generic hamburger glyph instead of a meaningful icon.
        var hub = ReadSource("src", "OpenClaw.Tray.WinUI", "Controls", "SettingsShellView.xaml.cs");
        var settings = System.Xml.Linq.XElement.Parse(ReadSource("src", "OpenClaw.Tray.WinUI", "Controls", "SettingsShellView.xaml"));
        var fallbackTags = System.Text.RegularExpressions.Regex
            .Matches(hub, "\\{\\s*\"([a-z-]+)\",")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        var menu = settings.Descendants().Single(element => element.Name.LocalName == "NavigationView.MenuItems");
        var systemSvgTags = menu.Elements()
            .SkipWhile(element => (string?)element.Attribute("Content") != "System")
            .Skip(1)
            .TakeWhile(element => element.Name.LocalName is not ("NavigationViewItemHeader" or "NavigationViewItemSeparator"))
            .Where(element => element.Descendants().Any(icon => icon.Name.LocalName == "ImageIcon"))
            .Select(element => (string?)element.Attribute("Tag"))
            .OfType<string>()
            .ToArray();

        var connection = Assert.Single(menu.Elements(),
            element => (string?)element.Attribute("Tag") == "connection");
        Assert.Contains(connection.Descendants(), icon => icon.Name.LocalName == "ImageIcon");
        Assert.Contains("connection", fallbackTags);
        Assert.Contains("about", systemSvgTags);
        Assert.All(systemSvgTags, tag => Assert.Contains(tag, fallbackTags));
    }

    [Theory]
    [InlineData("PermissionsPage.xaml.cs", "private void OnCopyMcpToken(", 1)]
    [InlineData("PermissionsPage.xaml.cs", "private void OnCopyMcpUrl(", 1)]
    [InlineData("ConnectionPage.xaml.cs", "private void SetGatewayHostActionStatus(", 1)]
    [InlineData("ConnectionPage.xaml.cs", "private async Task OnApplyRepairCodeAsync(", 1)]
    [InlineData("ConnectionPage.xaml.cs", "private void ShowConnectivityResult(", 1)]
    public void ActionResultSurfaces_AnnounceTheirResultToScreenReaders(string page, string method, int expected)
    {
        // Retire when native UI tests can observe UIA notification events for these action results (#1946).
        var source = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", page);
        var start = source.IndexOf(method, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{method} not found in {page}");
        var end = source.IndexOf("\n    private ", start + method.Length, StringComparison.Ordinal);
        var body = source[start..(end < 0 ? source.Length : end)];
        var announcements = body.Split("AutomationAnnouncer.Announce(").Length - 1;
        Assert.Equal(expected, announcements);
    }

    [Fact]
    public void SettingsSave_AnnouncesARepeatWhileTheConfirmationStaysOpen()
    {
        var body = MethodBody("SettingsPage.xaml.cs", "private void ShowSavedIndicator()");
        Assert.Contains("if (SavedInfoBar.IsOpen)", body);
        Assert.Contains("AutomationAnnouncer.Announce(SavedInfoBar, SavedInfoBar.Title);", body);
        var announce = body.IndexOf("AutomationAnnouncer.Announce(SavedInfoBar, SavedInfoBar.Title);", StringComparison.Ordinal);
        var open = body.IndexOf("SavedInfoBar.IsOpen = true;", StringComparison.Ordinal);
        Assert.True(announce >= 0 && open > announce);
    }

    [Fact]
    public void GatewayHostActions_AnnounceFinalResultsOnly()
    {
        var source = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", "ConnectionPage.xaml.cs");
        Assert.Contains("gateway in {accessPlan.DistroName}…\", announce: false);", source);
        Assert.Contains("Reconnecting…\", announce: false);", source);
        Assert.Contains("AutomationAnnouncer.Announce(this, $\"Gateway {PastTense(action)}.\");", source);
    }

    [Theory]
    [InlineData("private void OnAddBack(")]
    [InlineData("private async Task OnAddSaveAsync(")]
    [InlineData("private async Task OnConnectSavedGatewayAsync(")]
    [InlineData("private void OnPageUnloaded(")]
    public void LeavingTheAddForm_StopsThePendingConnectivityProbe(string method)
    {
        var source = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", "ConnectionPage.xaml.cs");
        var start = source.IndexOf(method, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{method} not found");
        var end = source.IndexOf("\n    private ", start + method.Length, StringComparison.Ordinal);
        Assert.Contains("StopConnectivityTest();", source[start..end]);
    }

    // The behavioral gate lives in AddGatewayConnectivityTest; the page must feed it the Add-form state.
    [Fact]
    public void ConnectivityTest_IsGatedOnTheAddForm()
    {
        var body = MethodBody("ConnectionPage.xaml.cs", "private void ScheduleConnectivityTest(");
        // IsLoaded: Unloaded keeps the Add intent, and a late LostFocus must not probe from a detached page.
        Assert.Contains("isFormOpen: () => IsLoaded && _userIntent == UserIntent.AddingGateway", body);
    }
    // Setting the URL fires TextChanged, which schedules a probe only if the form is already marked open.
    [Fact]
    public void AddDiscoveredGateway_OpensTheFormBeforeFillingInTheUrl()
    {
        var body = MethodBody("ConnectionPage.xaml.cs", "private void OnAddDiscoveredGateway(");
        var intent = body.IndexOf("_userIntent = UserIntent.AddingGateway;", StringComparison.Ordinal);
        var url = body.IndexOf("DirectUrlBox.Text = url;", StringComparison.Ordinal);
        Assert.True(intent >= 0 && url >= 0, "Expected both the intent and URL assignments.");
        Assert.True(intent < url, "_userIntent must be set before DirectUrlBox.Text.");
    }

    // The URL box stays editable while saving, so an edit during the await can start a new probe.
    // Only a Stop after the save completes, on its success path, catches that probe.
    [Theory]
    [InlineData("private async Task DoDirectConnectFromAddFormAsync(", "await _gatewayDirectConnectService.ConnectAsync(", "_userIntent = UserIntent.None;")]
    [InlineData("private async Task DoApplySetupCodeFromAddFormAsync(", "await _connectionManager.ApplySetupCodeAsync(code, sshConfig);", "if (result.Outcome == SetupCodeOutcome.Success)")]
    public void SuccessfulAddFormSave_StopsAProbeStartedDuringTheSave(string method, string save, string success)
    {
        var body = MethodBody("ConnectionPage.xaml.cs", method);
        var saved = body.IndexOf(save, StringComparison.Ordinal);
        Assert.True(saved >= 0, $"{method}: save await not found");
        var succeeded = body.IndexOf(success, saved, StringComparison.Ordinal);
        Assert.True(succeeded > saved, $"{method}: success path must follow the save await");
        var stop = body.IndexOf("StopConnectivityTest();", saved, StringComparison.Ordinal);
        var reload = body.IndexOf("LoadSavedGateways();", saved, StringComparison.Ordinal);
        Assert.True(stop > succeeded && reload > stop,
            $"{method} must, after the save succeeds, stop the probe and then reload the gateway list");
        Assert.DoesNotContain("}", body[succeeded..stop]);
    }

    // Stopping must also remove any "Testing connection…" or result text already on screen.
    [Fact]
    public void StopConnectivityTest_ClearsAndCollapsesTheResultText()
    {
        var body = MethodBody("ConnectionPage.xaml.cs", "private void StopConnectivityTest(");
        Assert.Contains("_connectivityTest?.Stop();", body);
        Assert.Contains("AddTestResultText.Text = \"\";", body);
        Assert.Contains("AddTestResultText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;", body);
    }

    private static string MethodBody(string page, string method)
    {
        var source = ReadSource("src", "OpenClaw.Tray.WinUI", "Pages", page);
        var start = source.IndexOf(method, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{method} not found in {page}");
        var end = source.IndexOf("\n    private ", start + method.Length, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    private static string ReadSource(params string[] relativePathParts)
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        return File.ReadAllText(Path.Combine(new[] { root }.Concat(relativePathParts).ToArray()));
    }
}
