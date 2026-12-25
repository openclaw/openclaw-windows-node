using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using OpenClaw.SetupEngine;
using OpenClaw.SetupEngine.UI.Controls;
using OpenClawTray.Helpers;

namespace OpenClaw.SetupEngine.UI.Pages;

public sealed partial class SecurityNoticePage : Page
{
    private SetupConfig? _config;

    public SecurityNoticePage()
    {
        InitializeComponent();
        // Setup is hosted in a separate assembly. Resolve the host's resources
        // explicitly when WinUI would otherwise keep the XAML fallback text.
        WelcomeTitle.Text = SetupLocalization.GetString("Onboarding_V2_WelcomeTitle.Text");
        PcFeature.Header = SetupLocalization.GetString("Onboarding_V2_WelcomePc.Header");
        PcFeature.Description = SetupLocalization.GetString("Onboarding_V2_WelcomePc.Description");
        GatewayFeature.Header = SetupLocalization.GetString("Onboarding_V2_WelcomeGateway.Header");
        GatewayFeature.Description = SetupLocalization.GetString("Onboarding_V2_WelcomeGateway.Description");
        ChatFeature.Header = SetupLocalization.GetString("Onboarding_V2_WelcomeChat.Header");
        ChatFeature.Description = SetupLocalization.GetString("Onboarding_V2_WelcomeChat.Description");
        SafetyText.Text = SetupLocalization.GetString("Onboarding_Welcome_Safety.Text");
        SafetyLink.Content = SetupLocalization.GetString("Onboarding_Copy_SafetyLink.Content");
        ContinueButton.Content = SetupLocalization.GetString("Onboarding_V2_Continue.Content");
        WelcomeDescription.Text = SetupLocalization.GetString("Onboarding_Flow_WelcomeDescription.Text");
        ChatFeature.HeaderIcon = FluentIconCatalog.Build(FluentIconCatalog.Chat, 18);
        PcFeature.HeaderIcon = FluentIconCatalog.Build(FluentIconCatalog.System, 18);
        GatewayFeature.HeaderIcon = FluentIconCatalog.Build(FluentIconCatalog.ServerEnvironment, 18);
        SetupRowPresentation.StyleHeaders(PcFeature, GatewayFeature, ChatFeature);
        SafetyTitle.Text = SetupLocalization.GetString("Onboarding_V2_WelcomeTrust.Title");
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _config = e.Parameter as SetupConfig ?? new SetupConfig();
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        SetupWindow.Active?.NavigateToWelcome();
    }
}
