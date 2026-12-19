using OpenClaw.SetupEngine.UI;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Pins the resw entry name to ResourceMap path mapping that SetupLocalization uses for x:Uid
/// property entries. MakePri stores an entry name as a hierarchy, so the paths below are the shape
/// a PRI dump shows for the same entries (for example
/// <c>Resources/Key/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name</c>).
/// </summary>
public sealed class SetupResourceKeyPathTests
{
    [Theory]
    [InlineData("Onboarding_Ready_LaunchAtLogin", "Onboarding_Ready_LaunchAtLogin")]
    [InlineData("Onboarding_Copy_GatewayTitle.Text", "Onboarding_Copy_GatewayTitle/Text")]
    [InlineData("SettingsSaveButton.Content", "SettingsSaveButton/Content")]
    [InlineData("SearchInput.AutomationProperties.Name", "SearchInput/AutomationProperties/Name")]
    [InlineData("Onboarding_V2_ProfileSelector.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "Onboarding_V2_ProfileSelector/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name")]
    [InlineData("Onboarding_Copy_GatewaySelector.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "Onboarding_Copy_GatewaySelector/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name")]
    [InlineData("Onboarding_Copy_GatewaySelector.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.HelpText",
        "Onboarding_Copy_GatewaySelector/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/HelpText")]
    public void ToResourceMapPath_SeparatesIdentifiersAndKeepsAttachedPropertyQualifiers(string resourceKey, string expected)
    {
        Assert.Equal(expected, SetupResourceKeyPath.ToResourceMapPath(resourceKey));
    }

    [Fact]
    public void ToResourceMapPath_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => SetupResourceKeyPath.ToResourceMapPath(null!));
    }
}
