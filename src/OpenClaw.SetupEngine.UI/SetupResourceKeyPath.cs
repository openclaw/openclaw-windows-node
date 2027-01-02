using System.Text;

namespace OpenClaw.SetupEngine.UI;

/// <summary>
/// Resource map path of a <c>.resw</c> entry name, which is the shape a <c>ResourceMap</c> lookup
/// takes. MakePri turns an entry name into a resource hierarchy, so the dots that separate its
/// identifiers become subtree boundaries: the entry <c>Onboarding_Copy_GatewayTitle.Text</c> is the
/// named resource <c>Text</c> under the subtree <c>Onboarding_Copy_GatewayTitle</c>. The dots of a
/// bracketed attached-property qualifier belong to that qualifier and stay in place, so
/// <c>Onboarding_V2_ProfileSelector.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name</c>
/// is <c>Onboarding_V2_ProfileSelector/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name</c>.
/// </summary>
internal static class SetupResourceKeyPath
{
    /// <summary>
    /// Maps a <c>.resw</c> entry name to the path a <c>ResourceMap.GetValue</c> call takes under
    /// the <c>Resources</c> subtree. An entry name without an identifier separator comes back
    /// unchanged.
    /// </summary>
    public static string ToResourceMapPath(string resourceKey)
    {
        ArgumentNullException.ThrowIfNull(resourceKey);
        var path = new StringBuilder(resourceKey.Length + 4);
        int qualifierDepth = 0;
        foreach (char character in resourceKey)
        {
            if (character == '[')
            {
                qualifierDepth++;
            }
            else if (character == ']' && qualifierDepth > 0)
            {
                qualifierDepth--;
            }
            path.Append(character == '.' && qualifierDepth == 0 ? '/' : character);
        }
        return path.ToString();
    }
}
