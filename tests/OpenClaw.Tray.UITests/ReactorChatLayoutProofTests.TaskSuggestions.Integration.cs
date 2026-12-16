// Merge contract: suggested-task surfaces follow Gateway palettes/geometry without remounting controls or drafts.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared.Themes;
using OpenClawTray.Chat;
using OpenClawTray.Helpers;
using OpenClawTray.Theming;
using Windows.System;
using static OpenClaw.Tray.UITests.TestSupport;

namespace OpenClaw.Tray.UITests;

public sealed partial class ReactorChatLayoutProofTests
{
    [NativeKeyboardTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [Trait("Category", "NativeKeyboard")]
    public async Task SuggestedTasks_GatewayThemeSwitchRetainsNativeOwnerAndUnsentForm(string theme)
    {
        var gateway = new TaskPanelGateway();
        using var owner = new ChatTaskSuggestionCoordinator(gateway); owner.Start(); await owner.RefreshAsync();
        await WithTaskReviewPanelAsync(owner, 480, 720, async (surface, _, handle) =>
        {
            var applicator = new AppThemeApplicator();
            Border? card = null; ToggleButton? disclosure = null; TextBox? profile = null;
            try
            {
                await ui.RunOnUIAsync(() =>
                {
                    surface.RequestedTheme = theme == "Dark" ? ElementTheme.Dark : ElementTheme.Light;
                    ThemeHelper.ApplyTheme(_reviewWindow!, theme, refreshThemeResources: true);
                });
                await TaskButtonAsync(surface, "Choose where to start the task", handle, VirtualKey.Space);
                await TaskButtonAsync(surface, "Start in cloud", handle, VirtualKey.Enter);
                await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                {
                    profile = FindDescendants<TextBox>(surface).SingleOrDefault(box => AutomationProperties.GetName(box) == "Configured cloud profile ID");
                    return profile is { IsLoaded: true, ActualHeight: > 0 };
                }, "theme integration unsent form ready"));
                await ui.RunOnUIAsync(() => profile!.Text = "synthetic-theme-retained-profile");
                await ReachWelcomeActionAsync(surface, handle, "Show instructions", true);
                await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => FindControl<ToggleButton>(surface, "ChatTaskInstructions").IsChecked == true, "theme integration disclosure expanded"));
                await ui.RunOnUIAsync(() => { card = TaskCard(surface); disclosure = FindControl<ToggleButton>(surface, "ChatTaskInstructions"); });
                await ui.RunOnUIAsync(() => Assert.Equal(theme == "Dark" ? ElementTheme.Dark : ElementTheme.Light, card!.ActualTheme));
                await ReviewCaptureAsync(surface, handle, $"integration-theme-{theme}-windows-before");
                foreach (var id in new[] { "crt", "manuscript" })
                {
                    var selected = BuiltinGatewayThemes.All.Single(entry => entry.Id == id);
                    var palette = selected.PaletteFor(theme == "Dark" ? ThemeColorMode.Dark : ThemeColorMode.Light);
                    await ui.RunOnUIAsync(() =>
                    {
                        Assert.True(applicator.Apply(selected, theme == "Dark" ? ThemeColorMode.Dark : ThemeColorMode.Light));
                        ThemeHelper.ApplyTheme(_reviewWindow!, theme, refreshThemeResources: true);
                        ChatThemeChanges.Refresh();
                    });
                    await ui.RunOnUIAsync(() => OnboardingNativeProof.NextCompositionAsync());
                    await ReviewCaptureAsync(surface, handle, $"integration-theme-{theme}-{id}");
                    await ui.RunOnUIAsync(() =>
                    {
                        Assert.Same(card, TaskCard(surface)); Assert.Same(disclosure, FindControl<ToggleButton>(surface, "ChatTaskInstructions"));
                        Assert.Same(profile, FindDescendants<TextBox>(surface).Single(box => AutomationProperties.GetName(box) == "Configured cloud profile ID"));
                        Assert.Equal("synthetic-theme-retained-profile", profile!.Text); Assert.True(disclosure!.IsChecked);
                        Assert.Equal(16 * palette.Radii.Scale, card!.CornerRadius.TopLeft, 2);
                        Assert.Equal(Color(palette.Card), Assert.IsType<SolidColorBrush>(card.Background).Color);
                        var prompt = FindDescendants<TextBlock>(surface).Single(text => text.Text == OpenClaw.TestSupport.Gateway.FixtureTaskSuggestions.Prompt);
                        Assert.Equal(ChatVisuals.CodeFontFamily, prompt.FontFamily.Source);
                    });
                }
                await ui.RunOnUIAsync(() => { Assert.True(applicator.Apply(null)); ThemeHelper.ApplyTheme(_reviewWindow!, theme, refreshThemeResources: true); });
                await ui.RunOnUIAsync(() => Assert.Equal(16, TaskCard(surface).CornerRadius.TopLeft, 2));
                await ReviewCaptureAsync(surface, handle, $"integration-theme-{theme}-windows-restored");
                Assert.Empty(gateway.Accepts);
            }
            finally { await ui.RunOnUIAsync(() => applicator.Apply(null)); }
        }, themeName: theme);
    }

    private static global::Windows.UI.Color Color(ThemeColor color) => global::Windows.UI.Color.FromArgb(color.A, color.R, color.G, color.B);
}
