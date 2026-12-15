using System;
using System.IO;
using OpenClawTray.Services;

namespace OpenClawTray.Helpers;

/// <summary>
/// Applies the <c>OPENCLAW_LANGUAGE</c> development override for one launch only.
/// </summary>
/// <remarks>
/// The override has to reach two resource paths. Code-behind strings and the setup pages look
/// up through a <c>ResourceContext</c> qualifier, which is process state. XAML <c>x:Uid</c>
/// strings instead resolve in the app language, and in a packaged build that language is the
/// per-app preference Windows persists for the package: leaving it set would keep Companion in
/// the development language long after the launch that asked for it. So the previous preference
/// is recorded before it is changed and put back when the process exits, or by the next launch
/// that runs without the variable, whichever comes first. Unpackaged runs keep the app language
/// in memory and never write that file.
/// <para>
/// The record lives in the package's own local folder rather than the tray data directory. That
/// folder belongs to the package identity, so an overridden launch from an isolated
/// <c>OPENCLAW_TRAY_DATA_DIR</c> leaves the record where a normal launch of the same package
/// looks for it, and the user's language comes back either way.
/// </para>
/// </remarks>
internal static class LaunchScopedLanguageOverride
{
    private const string RestoreFileName = "language-override.restore";

    /// <summary>
    /// Applies <paramref name="language"/> for this launch, or puts back the preference an
    /// earlier overridden launch could not restore when <paramref name="language"/> is null.
    /// </summary>
    public static void Apply(string? language)
    {
        // Only a packaged launch persists the preference, so only it records a restore path.
        var restorePath = PackageHelper.IsPackaged ? ResolveRestorePath() : null;

        if (string.IsNullOrEmpty(language))
        {
            if (restorePath is not null && TryReadRecordedPreference(restorePath, out var recorded))
                RestorePreference(recorded, restorePath);
            return;
        }

        // Code-behind and setup-page lookups: process state only, nothing to undo.
        LocalizationHelper.SetLanguageOverride(language);

        // XAML x:Uid: Windows persists this for a packaged app, so know what to put back.
        var previous = RememberPreviousPreference(restorePath);
        LocalizationHelper.SetApplicationLanguageOverride(language);
        if (previous is not null)
        {
            var restoreLanguage = previous;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RestorePreference(restoreLanguage, restorePath);
        }
    }

    /// <summary>
    /// Path of the restore record in the package's local folder, which Windows binds to the
    /// package identity and not to <c>OPENCLAW_TRAY_DATA_DIR</c>. Null when Windows does not
    /// report the folder; the launch then still restores on exit, without a record to survive
    /// a forced termination.
    /// </summary>
    private static string? ResolveRestorePath()
    {
        try
        {
            // This is the package's ApplicationData.LocalFolder, reached through the opener
            // Windows requires outside an AppContainer: a packaged desktop process runs at
            // medium integrity, where Windows.Storage.ApplicationData.Current throws.
            var packageData = global::Windows.Management.Core.ApplicationDataManager.CreateForPackageFamily(
                global::Windows.ApplicationModel.Package.Current.Id.FamilyName);
            return Path.Combine(packageData.LocalFolder.Path, RestoreFileName);
        }
        // slopwatch-ignore: SW003 A launch is better served starting than failing over the restore record.
        catch (Exception ex)
        {
            Logger.Warn($"Launch language override: Could not resolve the package local folder: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Returns the app-language preference to put back when this launch ends, recording it for
    /// a launch that never reaches exit. Null when an unpackaged host has nothing to restore.
    /// </summary>
    private static string? RememberPreviousPreference(string? restorePath)
    {
        if (!PackageHelper.IsPackaged)
            return null;

        // An existing file holds the preference recorded by a launch that has not restored it
        // yet: that is the user's real language, not the override in effect now.
        if (restorePath is not null && TryReadRecordedPreference(restorePath, out var recorded))
            return recorded;

        string previous;
        try
        {
            previous = global::Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride ?? string.Empty;
        }
        // slopwatch-ignore: SW003 Without the Windows runtime the override simply stays launch-scoped in memory.
        catch (Exception ex)
        {
            Logger.Warn($"Launch language override: Could not read the app language preference: {ex.Message}");
            return null;
        }

        if (restorePath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(restorePath)!);
                File.WriteAllText(restorePath, previous);
            }
            // slopwatch-ignore: SW003 The launch still restores on exit; only the crash-safe record is skipped.
            catch (Exception ex)
            {
                Logger.Warn($"Launch language override: Could not record the app language preference: {ex.Message}");
            }
        }

        return previous;
    }

    private static bool TryReadRecordedPreference(string restorePath, out string preference)
    {
        preference = string.Empty;
        if (!File.Exists(restorePath))
            return false;

        try
        {
            preference = File.ReadAllText(restorePath).Trim();
            return true;
        }
        // slopwatch-ignore: SW003 A launch is better served starting than failing over leftover override state.
        catch (Exception ex)
        {
            Logger.Warn($"Launch language override: Could not read {RestoreFileName}: {ex.Message}");
            return false;
        }
    }

    private static void RestorePreference(string preference, string? restorePath)
    {
        try
        {
            // An empty value removes the override, so the app follows the Windows display
            // language again, exactly as it did before the overridden launch. The Windows App
            // SDK setter rejects an empty tag, so clearing goes through the Windows property
            // alone; a real preference is applied to both so this launch resolves resources in
            // the language the next launch will use.
            global::Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = preference;
            if (!string.IsNullOrEmpty(preference))
                LocalizationHelper.SetApplicationLanguageOverride(preference);
            if (restorePath is not null)
                File.Delete(restorePath);
        }
        // slopwatch-ignore: SW003 Keep the file so the next launch retries the restore.
        catch (Exception ex)
        {
            Logger.Warn($"Launch language override: Could not restore the app language preference '{preference}': {ex.Message}");
        }
    }
}
