// Shared access cards in the attachment rail. Draft path context is a separate menu.
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Shared.Mxc;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ReactorSharedFoldersProps(ChatFolderAccessController Controller,
    SandboxStatus Status, IReadOnlyList<string> References, Element[] Attachments);

/// <summary>Renders committed effective access, never draft selection, as shared folder cards.</summary>
internal sealed class ReactorSharedFolders : Component<ReactorSharedFoldersProps>
{
    public override Element Render()
    {
        var controller = Props.Controller;
        var (_, setRevision) = UseState(0, threadSafe: true);
        var counter = UseRef(0);
        var anchors = UseRef(new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase));
        void CloseFlyouts()
        {
            foreach (var anchor in anchors.Current.Values.ToArray())
                anchor.Flyout?.Hide();
        }
        UseEffect((Func<Action>)(() =>
        {
            void Changed() => setRevision(++counter.Current);
            controller.Changed += Changed;
            _ = controller.InitializeAsync();
            return () => controller.Changed -= Changed;
        }), controller);
        var service = controller.Folders;
        var policy = service.CaptureSnapshot();
        var rows = policy?.Folders ?? [];
        string L(string key) => LocalizationHelper.GetString(key);
        Element Manage(string? path = null) => Button(TextBlock(L("SharedFolders_Manage"))
                .FontSize(12).TextWrapping(TextWrapping.Wrap), () => { CloseFlyouts(); controller.OpenSettings(path); })
            .SubtleButton().AutomationName(L("SharedFolders_Manage"))
            .IsEnabled(controller.CanOpenSettings).AutomationId("ChatFoldersSettings");
        Element ManageSystemTools() => Button(TextBlock(L("SharedFolders_ManageSystemTools"))
                .FontSize(12).TextWrapping(TextWrapping.Wrap),
                () => { CloseFlyouts(); _ = controller.OpenSystemToolsAsync(); })
            .SubtleButton().AutomationName(L("SharedFolders_ManageSystemTools"))
            .IsEnabled(controller.CanOpenSystemTools).AutomationId("ChatFoldersSystemToolsSettings");

        Element Folder(MxcFolderAccess folder)
        {
            var name = Path.GetFileName(folder.Path);
            var status = service.Describe(folder);
            return Component<ChatAttachmentChip, ChatAttachmentChipProps>(new(name,
                    LocalizationHelper.Format("SharedFolders_RemoveNamed", name),
                    focusState => { CloseFlyouts(); _ = controller.RevokeAsync(folder.Path); }, 220,
                    Glyph: FluentIconCatalog.Folder,
                    ToolTip: folder.Path + "\n" + status,
                    AccessibleName: name + ": " + status + ". " + L("SharedFolders_AllChats"),
                    AutomationId: "ChatSharedFolder",
                    CanRemove: controller.CanRevoke && folder.Source?.IsRuntime != true))
                .WithKey("shared-folder:" + folder.Path.ToUpperInvariant());
        }

        Element Context(MxcFolderAccess folder)
        {
            var included = Props.References.Any(path => MxcFolderPermissions.SamePath(path, folder.Path));
            var action = L(included ? "SharedFolders_RemoveContext" : "SharedFolders_IncludeContext");
            return Button(VStack(2,
                    TextBlock(Path.GetFileName(folder.Path)).FontSize(12).TextWrapping(TextWrapping.Wrap),
                    SandboxFolderAccessService.IsAllowed(folder) ? Empty() :
                        TextBlock(L("SharedFolders_ContextNoAccess")).FontSize(11).TextWrapping(TextWrapping.Wrap),
                    TextBlock(action).FontSize(11).TextWrapping(TextWrapping.Wrap)
                        .Foreground(Theme.Ref("ChatSecondaryTextBrush"))), () =>
                    {
                        if (included) controller.RemoveFromMessage(folder.Path);
                        else controller.IncludeInMessage(folder.Path);
                    }).SubtleButton().HAlign(HorizontalAlignment.Stretch)
                .HorizontalContentAlignment(HorizontalAlignment.Left)
                .ToolTip(folder.Path + "\n" + service.Describe(folder))
                .AutomationName(folder.Path + ": " + service.Describe(folder) + ". " + action)
                .AutomationId(included ? "ChatFolderRemoveContext" : "ChatFolderIncludeContext")
                .WithKey("context:" + folder.Path.ToUpperInvariant());
        }

        var allowed = rows.Where(SandboxFolderAccessService.IsAllowed).ToArray();
        var cards = new List<Element>
        {
            Flyout(Button(TextBlock(L("SharedFolders_AllChats")).FontSize(11)
                    .Foreground(Theme.Ref("ChatSecondaryTextBrush"))).SubtleButton().Padding(8, 4).MinHeight(28)
                    .AutomationName(L("SharedFolders_AllChats")).AutomationId("ChatFolderScope")
                    .OnMountAdd(control => anchors.Current["scope"] = (Button)control),
                VStack(8, TextBlock(L("SharedFolders_Scope")).FontSize(12).TextWrapping(TextWrapping.Wrap),
                    TextBlock(L("SharedFolders_SavedOnly")).FontSize(12).TextWrapping(TextWrapping.Wrap),
                    Manage()).Padding(12).MaxWidth(280))
        };
        cards.AddRange(allowed.Take(2).Select(Folder));
        cards.AddRange(Props.Attachments);
        var hiddenCount = Math.Max(0, allowed.Length - 2);
        if (hiddenCount > 0)
            cards.Add(Flyout(Button(TextBlock(LocalizationHelper.Format("SharedFolders_More", hiddenCount))
                    .FontSize(12)).SubtleButton().Padding(8, 4).MinHeight(28)
                    .AutomationName(LocalizationHelper.Format("SharedFolders_More", hiddenCount))
                    .AutomationId("ChatFoldersOverflow")
                    .OnMountAdd(control => anchors.Current["overflow"] = (Button)control),
                ScrollViewer(VStack(4, allowed.Skip(2).Select(Folder).ToArray())
                    .Padding(8).MaxWidth(300)).MaxHeight(380)));
        cards.Add(Button(HStack(4,
                TextBlock(FluentIconCatalog.Add).FontFamily(FluentIconCatalog.SymbolThemeFontFamily).FontSize(12),
                TextBlock(L("SharedFolders_Grant")).FontSize(12)), () => _ = controller.PickAsync())
            .SubtleButton().Padding(8, 4).MinHeight(28).ToolTip(L("SharedFolders_ShortScope"))
            .AutomationName(L("SharedFolders_Grant")).IsEnabled(controller.CanPick).AutomationId("ChatGrantFolderAccess"));
        var contexts = allowed.Concat(policy is null ? [] : Props.References.Select(policy.Inspect))
            .DistinctBy(folder => folder.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (contexts.Length > 0)
            cards.Add(Flyout(Button(TextBlock(LocalizationHelper.Format("SharedFolders_MessagePaths", Props.References.Count))
                        .FontSize(11)).SubtleButton().Padding(8, 4).MinHeight(28)
                    .AutomationId("ChatFolderContexts").ToolTip(L("SharedFolders_ContextIncluded"))
                    .OnMountAdd(control => anchors.Current["context"] = (Button)control),
                ScrollViewer(VStack(8,
                    TextBlock(L("SharedFolders_ContextIncluded")).FontSize(12).TextWrapping(TextWrapping.Wrap),
                    VStack(4, contexts.Select(Context).ToArray())).Padding(12).MaxWidth(300)).MaxHeight(380)));
        if (Props.Status != SandboxStatus.Available)
        {
            var state = Props.Status switch
            {
                SandboxStatus.Disabled => "Disabled",
                SandboxStatus.Compatibility => "Compatibility",
                SandboxStatus.Unavailable => "Unavailable",
                _ => "Checking",
            };
            var label = L(Props.Status == SandboxStatus.Disabled ? "SharedFolders_ToolsOff" : "Chat_Composer_Sandbox_" + state);
            var reason = L("Chat_Composer_Sandbox_" + state + "Description");
            cards.Add(Flyout(Button(TextBlock(label).FontSize(11)
                    .Foreground(Theme.Ref("ChatSecondaryTextBrush"))).SubtleButton().Padding(8, 4).MinHeight(28)
                    .AutomationName(label).ToolTip(reason).AutomationId("ChatFoldersRuntimeWarning")
                    .OnMountAdd(control => anchors.Current["runtime"] = (Button)control),
                VStack(8, TextBlock(reason).FontSize(12).TextWrapping(TextWrapping.Wrap)
                    .AutomationId("ChatFoldersRuntimeReason"),
                    Props.Status == SandboxStatus.Disabled ? ManageSystemTools() : Manage()).Padding(12).MaxWidth(280)));
        }
        var children = new List<Element>
        {
            FlexRow(cards.ToArray()) with
            {
                Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap,
                ColumnGap = ChatVisuals.AttachmentChipGap, RowGap = ChatVisuals.AttachmentChipGap,
            }
        };
        if (controller.UpdatedPath is { } updated)
            children.Add(Button(TextBlock(L("SharedFolders_Updated")).FontSize(11),
                    () => { CloseFlyouts(); controller.OpenSettings(updated); }).SubtleButton().Padding(8, 4)
                .IsEnabled(controller.CanOpenSettings).AutomationName(L("SharedFolders_Updated") +
                    (string.IsNullOrEmpty(controller.Notice) ? "" : ". " + controller.Notice))
                .ToolTip(string.IsNullOrEmpty(controller.Notice) ? updated : controller.Notice)
                .AutomationId("ChatFolderAccessUpdated").LiveRegion(AutomationLiveSetting.Polite));
        if (controller.HasError && !string.IsNullOrEmpty(controller.Notice))
            children.Add(TextBlock(controller.Notice).FontSize(12).TextWrapping(TextWrapping.Wrap)
                .AutomationId("ChatFolderAccessNotice").LiveRegion(AutomationLiveSetting.Polite));
        return VStack(4, children.ToArray()).AutomationId("ChatSharedFolders");
    }
}
