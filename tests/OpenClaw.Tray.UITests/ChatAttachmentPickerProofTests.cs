using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Pages;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;
using static OpenClaw.Tray.UITests.TestSupport;

namespace OpenClaw.Tray.UITests;

/// <summary>Drives the composer's attach action through the real Windows file picker.</summary>
[Collection(UICollection.Name)]
public sealed class ChatAttachmentPickerProofTests(UIThreadFixture ui)
{
    private static readonly TimeSpan PickerTimeout = TimeSpan.FromSeconds(30);
    private const uint EnabledPopup = 6, Command = 0x0111;

    [Fact]
    public async Task FileOpenInAnotherProgram_ExplainsFailureThenAttachesOnceClosed()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("report.docx");
        await File.WriteAllTextAsync(path, "finished");

        // Word and Excel hold an open document with this access and sharing.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var (attached, error) = await AttachAsync(path);
            Assert.Empty(attached);
            Assert.NotNull(error);
            Assert.Contains("report.docx", error);
            Assert.DoesNotContain("ChatPage_", error);
        }

        var (retried, retryError) = await AttachAsync(path);
        Assert.Null(retryError);
        Assert.Equal("report.docx", Assert.Single(retried).FileName);
        Assert.Equal("finished", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(retried[0].Content)));
    }

    [Fact]
    public async Task FileOverSizeLimit_StillExplainsLimit()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("large.bin");
        using (var file = File.Create(path))
            file.SetLength(ChatAttachment.MaxSizeBytes + 1);

        var (attached, error) = await AttachAsync(path);

        Assert.Empty(attached);
        Assert.Contains("File is too large", error);
    }

    private async Task<(IReadOnlyList<ChatAttachment> Attached, string? Error)> AttachAsync(string path)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        List<ChatAttachment> attached = [];
        ChatPage? page = null;
        Task? operation = null;
        ContentDialog? dialog = null;
        var owner = IntPtr.Zero;
        try
        {
            await ui.RunOnUIAsync(() =>
            {
                page = new ChatPage();
                ui.Container.Children.Add(page);
                typeof(ChatPage).GetField("_ownerWindow", fields)!.SetValue(page, ui.TestWindow);
                owner = WinRT.Interop.WindowNative.GetWindowHandle(ui.TestWindow);
                Action<IReadOnlyList<ChatAttachment>> append = attached.AddRange;
                operation = (Task)typeof(ChatPage).GetMethod("PickAndAttachFileAsync", fields)!.Invoke(page, [append])!;
            });
            await ChooseFileAsync(owner, path);
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
            {
                dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page!.XamlRoot)
                    .Select(popup => popup.Child).OfType<ContentDialog>().SingleOrDefault();
                return dialog is not null || operation!.IsCompleted;
            }, "attachment result"));

            string? error = null;
            await ui.RunOnUIAsync(() =>
            {
                error = dialog?.Content as string;
                dialog?.Hide();
            });
            await operation!.WaitAsync(PickerTimeout);
            return (attached, error);
        }
        finally
        {
            if (operation is { IsCompleted: false })
            {
                const int cancel = 2;
                PostMessage(GetWindow(owner, EnabledPopup), Command, cancel, IntPtr.Zero);
                await operation.WaitAsync(PickerTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            await ui.RunOnUIAsync(() => { ui.Container.Children.Remove(page); });
        }
    }

    private static async Task ChooseFileAsync(IntPtr owner, string path)
    {
        const uint setText = 0x000C, abortIfHung = 0x0002;
        const int fileNameCombo = 0x047C, ok = 1;
        var picker = IntPtr.Zero;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < PickerTimeout)
        {
            if (picker == IntPtr.Zero)
            {
                var popup = GetWindow(owner, EnabledPopup);
                if (popup != IntPtr.Zero && popup != owner && IsWindowVisible(popup) &&
                    GetDlgItem(popup, fileNameCombo) != IntPtr.Zero)
                    picker = popup;
            }
            else if (!IsWindow(picker))
            {
                return;
            }
            else
            {
                // The picker can overwrite early input while it loads, so repeat until it accepts the file.
                var combo = FindWindowEx(GetDlgItem(picker, fileNameCombo), IntPtr.Zero, "ComboBox", null);
                var edit = FindWindowEx(combo, IntPtr.Zero, "Edit", null);
                SendMessageTimeout(edit, setText, IntPtr.Zero, path, abortIfHung, 5000, out _);
                PostMessage(picker, Command, ok, GetDlgItem(picker, ok));
            }
            await Task.Delay(100); // test-timing-exception: spaces native-window polls; exits as soon as the picker closes
        }
        Assert.Fail($"The Windows file picker did not {(picker == IntPtr.Zero ? "open" : "accept the file")}.");
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relationship);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
