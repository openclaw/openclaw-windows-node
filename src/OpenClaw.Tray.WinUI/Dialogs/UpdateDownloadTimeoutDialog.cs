using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using System.Threading.Tasks;
using WinUIEx;

namespace OpenClawTray.Dialogs;

/// <summary>
/// Visible notice that an update download stopped for inactivity.
/// A window, not a ContentDialog, so startup and a Hub-less manual check
/// do not depend on a XAML root.
/// </summary>
public sealed class UpdateDownloadTimeoutDialog : WindowEx
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public UpdateDownloadTimeoutDialog(string messageKey = "Update_Message_DownloadTimedOut")
    {
        Title = LocalizationHelper.GetString("Update_Title_DownloadTimedOut");
        this.SetWindowSize(480, 220);
        this.CenterOnScreen();
        this.SetIcon("Assets\\openclaw.ico");
        SystemBackdrop = new MicaBackdrop();

        var message = LocalizationHelper.Format(
            messageKey,
            LocalizationHelper.GetString("Menu_CheckForUpdates"));
        var root = new StackPanel
        {
            Padding = new Thickness(24),
            Spacing = 16
        };
        root.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap
        });
        var ok = new Button
        {
            Content = LocalizationHelper.GetString("Update_OK"),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        ok.Click += (_, _) => Close();
        root.Children.Add(ok);
        Content = root;
        Theming.BackdropPolicy.Apply(this);
        Closed += (_, _) => _closed.TrySetResult();
        Logger.Info("[Update] Download timeout notice shown");
    }

    public Task ShowAsync()
    {
        Activate();
        return _closed.Task;
    }
}
