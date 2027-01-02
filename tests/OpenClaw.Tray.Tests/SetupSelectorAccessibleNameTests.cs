using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Pins that the two setup list selectors take their accessible names from the same resw entries
/// their <c>x:Uid</c> declares, resolved through <c>SetupLocalization</c>. A page hosted inside the
/// OpenClaw.SetupEngine.UI assembly does not resolve those entries from the host resources, so a
/// list named only by XAML keeps its English fallback text on a Korean Windows install.
/// </summary>
public sealed class SetupSelectorAccessibleNameTests
{
    private const string AutomationPropertyPrefix = ".[using:Microsoft.UI.Xaml.Automation]AutomationProperties.";

    private static readonly string[] Locales =
        ["en-us", "fr-fr", "ko-kr", "nl-nl", "pt-br", "zh-cn", "zh-tw"];

    private static readonly Dictionary<string, Dictionary<string, string?>> StringsByLocale = new(StringComparer.Ordinal);

    [Fact]
    public void GatewaySelector_AnnouncesTheLocalizedSetupMethodName()
    {
        AssertSelectorResolvesItsXUidProperties("WelcomePage", "GatewayChoiceSelector", "Name", "HelpText");
    }

    [Fact]
    public void ProfileSelector_AnnouncesTheLocalizedCapabilityProfileName()
    {
        AssertSelectorResolvesItsXUidProperties("CapabilitiesPage", "ProfileSelector", "Name");
    }

    private static void AssertSelectorResolvesItsXUidProperties(
        string pageName, string selectorName, params string[] propertyNames)
    {
        var repository = TestRepositoryPaths.GetRepositoryRoot();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var xaml = XDocument.Load(Path.Combine(repository, "src", "OpenClaw.SetupEngine.UI", "Pages", pageName + ".xaml"));
        var selector = Assert.Single(xaml.Descendants(),
            element => (string?)element.Attribute(x + "Name") == selectorName);
        string uid = Assert.IsType<string>((string?)selector.Attribute(x + "Uid"));
        Assert.False(string.IsNullOrWhiteSpace(uid));

        string code = Regex.Replace(File.ReadAllText(Path.Combine(
            repository, "src", "OpenClaw.SetupEngine.UI", "Pages", pageName + ".xaml.cs")), @"\s+", " ");
        var english = Strings("en-us");

        foreach (string propertyName in propertyNames)
        {
            string key = uid + AutomationPropertyPrefix + propertyName;
            string setter = propertyName == "Name" ? "SetName" : "SetHelpText";
            Assert.Contains(
                $"AutomationProperties.{setter}({selectorName}, SetupLocalization.GetString(\"{key}\"))",
                code);
            Assert.Equal(
                english[key],
                (string?)selector.Attribute("AutomationProperties." + propertyName));
            foreach (string locale in Locales)
                Assert.False(string.IsNullOrWhiteSpace(Strings(locale).GetValueOrDefault(key)),
                    $"{locale} does not define '{key}'");
            Assert.NotEqual(english[key], Strings("ko-kr")[key]);
        }
    }

    private static Dictionary<string, string?> Strings(string locale)
    {
        if (StringsByLocale.TryGetValue(locale, out var cached))
            return cached;
        var strings = XDocument.Parse(File.ReadAllText(Path.Combine(
                TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Strings", locale, "Resources.resw")))
            .Descendants("data")
            .ToDictionary(
                item => item.Attribute("name")!.Value,
                item => item.Element("value")?.Value,
                StringComparer.Ordinal);
        StringsByLocale[locale] = strings;
        return strings;
    }
}
