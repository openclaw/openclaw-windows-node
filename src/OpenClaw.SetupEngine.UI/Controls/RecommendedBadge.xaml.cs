using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OpenClaw.SetupEngine.UI.Controls;

public sealed partial class RecommendedBadge : UserControl
{
    public RecommendedBadge()
    {
        InitializeComponent();
        // Setup is hosted in a separate assembly. Resolve the host's resources
        // explicitly when WinUI would otherwise keep the XAML fallback text.
        Label.Text = SetupLocalization.GetString("Onboarding_Copy_Recommended.Text");
        Loaded += (_, _) => UpdateEnabledState();
        IsEnabledChanged += (_, _) => UpdateEnabledState();
    }

    private void UpdateEnabledState() =>
        VisualStateManager.GoToState(this, IsEnabled ? "Normal" : "Disabled", false);
}
