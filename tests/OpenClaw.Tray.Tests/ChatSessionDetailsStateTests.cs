using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatSessionDetailsStateTests
{
    // The web docks the card only beside its 768px reading column and two 30px gutters (300px card, 13px inset).
    private const double Wide = 1141;
    private const double Narrow = 1140;

    private static ChatSessionDetailsState Shown(double width, string presentation = "main")
    {
        var state = new ChatSessionDetailsState();
        state.SetTriggerAttached(true);
        state.Sync(presentation, width, known: true, hasContent: false);
        return state;
    }

    [Fact]
    public void WideConversation_DocksTheCardUntilTheToggleClosesIt()
    {
        var state = Shown(Wide);
        Assert.True(state.Docked);

        state.Toggle(keyboard: false);
        Assert.False(state.Opened);
        Assert.True(state.ShowsTrigger);
        state.Sync("main", Wide + 200, known: true, hasContent: true);
        Assert.False(state.Opened);

        state.Toggle(keyboard: false);
        Assert.True(state.Docked);
    }

    [Fact]
    public void NarrowConversation_FloatsTheCardOnlyWhenOpenedAndAnyOutsidePressOrEscapeClosesIt()
    {
        var state = Shown(Narrow);
        Assert.False(state.Opened);
        Assert.True(state.ShowsTrigger);

        state.Toggle(keyboard: false);
        Assert.True(state.Opened);
        Assert.False(state.Docked);
        state.DismissOutside();
        Assert.False(state.Opened);

        state.Toggle(keyboard: true);
        Assert.True(state.TryEscape(focusInside: false));
        Assert.False(state.Opened);
        Assert.False(state.TryEscape(focusInside: false));

        // A tiny conversation narrows the card instead of giving it a negative width.
        Assert.Equal(0d, ChatSessionDetailsState.WidthFor(5));
    }

    [Fact]
    public void DockedCard_IgnoresOutsidePressesAndEscapeClosesItOnlyFromInside()
    {
        var state = Shown(Wide);

        state.DismissOutside();
        Assert.True(state.Docked);
        Assert.False(state.TryEscape(focusInside: false));
        Assert.True(state.Opened);

        Assert.True(state.TryEscape(focusInside: true));
        Assert.False(state.Opened);
    }

    [Fact]
    public void ClosingCardRemainsDockedUntilExitCompletes_AndReopenCancelsClosing()
    {
        var state = Shown(Wide);
        state.Toggle(keyboard: false);

        Assert.False(state.Opened);
        Assert.True(state.Closing);
        Assert.True(state.Rendered);
        Assert.True(state.Docked);
        Assert.False(state.ShouldRead);

        state.Toggle(keyboard: false);
        Assert.True(state.Opened);
        Assert.False(state.Closing);

        state.Toggle(keyboard: false);
        state.CompleteClose();
        Assert.False(state.Rendered);
        Assert.False(state.Docked);
    }

    [Fact]
    public void ChatMakesRoomOnlyWhileADockedCardIsWanted()
    {
        var state = Shown(Wide);
        Assert.True(state.Reserving);

        // The room is released as the exit starts, while the closing card keeps its docked look.
        state.Toggle(keyboard: false);
        Assert.False(state.Reserving);
        Assert.True(state.Docked);
        state.CompleteClose();

        var floating = Shown(Narrow);
        floating.Toggle(keyboard: false);
        Assert.True(floating.Opened);
        Assert.False(floating.Reserving);
    }

    [Fact]
    public void ResizeThatDocksAnOpenFloatingCardDoesNotAnimateTheChatShift()
    {
        var state = Shown(Narrow);
        state.Toggle(keyboard: false);
        Assert.True(state.Animate);

        state.Sync("main", Wide, known: true, hasContent: false);
        Assert.True(state.Reserving);
        Assert.False(state.Animate);
    }

    [Fact]
    public void Resizing_HidesAnAutomaticCardButFloatsAnExplicitlyOpenedOne()
    {
        var state = Shown(Wide);
        state.Sync("main", Narrow, known: true, hasContent: false);
        Assert.False(state.Opened);
        state.Sync("main", Wide, known: true, hasContent: false);
        Assert.True(state.Docked);

        state.Toggle(keyboard: false);
        state.Toggle(keyboard: false);
        state.Sync("main", Narrow, known: true, hasContent: false);
        Assert.True(state.Opened);
        Assert.False(state.Docked);
    }

    [Fact]
    public void IntentFollowsThePresentation_AndWithdrawingTheToggleForgetsOnlyAnExplicitOpen()
    {
        var state = Shown(Wide);
        state.Toggle(keyboard: false);
        state.Sync("other", Wide, known: true, hasContent: false);
        Assert.True(state.Docked);

        state.Toggle(keyboard: false);
        state.SetTriggerAttached(false);
        state.SetTriggerAttached(true);
        Assert.False(state.Opened);

        var narrow = Shown(Narrow);
        narrow.Toggle(keyboard: false);
        narrow.SetConversationVisible(false);
        Assert.False(narrow.ShowsTrigger);
        narrow.SetConversationVisible(true);
        Assert.True(narrow.Opened);
        narrow.SetTriggerAttached(false);
        narrow.SetTriggerAttached(true);
        Assert.False(narrow.Opened);
    }

    [Fact]
    public void Reads_RunUntilFactsAreKnownAndThenOnlyWhileTheCardIsWanted()
    {
        var state = new ChatSessionDetailsState();
        state.Sync("main", Narrow, known: false, hasContent: false);
        Assert.False(state.ShouldRead);

        state.SetTriggerAttached(true);
        Assert.True(state.ShouldRead);
        Assert.False(state.ShowsTrigger);

        state.Sync("main", Narrow, known: true, hasContent: false);
        Assert.False(state.ShouldRead);
        Assert.True(state.ShowsTrigger);

        state.Toggle(keyboard: false);
        Assert.True(state.ShouldRead);
    }

    [Fact]
    public void OnlyViewChangesNotify_AndOnlyTheFirstMeasuredEntranceAndPointerOpeningsSlideIn()
    {
        var state = new ChatSessionDetailsState();
        var changes = 0;
        state.Changed += () => changes++;
        state.SetTriggerAttached(true);
        state.Sync("main", null, known: true, hasContent: false);
        Assert.False(state.Opened);
        state.Sync("main", Wide, known: true, hasContent: false);
        Assert.True(state.Animate);
        var settled = changes;

        state.Sync("main", Wide + 200, known: true, hasContent: true);
        Assert.Equal(settled, changes);

        state.Sync("main", Narrow, known: true, hasContent: true);
        state.Sync("main", Wide, known: true, hasContent: true);
        Assert.True(state.Docked);
        Assert.False(state.Animate);

        state.Toggle(keyboard: true);
        state.Toggle(keyboard: true);
        Assert.False(state.Animate);
        state.Toggle(keyboard: false);
        state.Toggle(keyboard: false);
        Assert.True(state.Animate);
        Assert.Equal(settled + 6, changes);
    }

    [Fact]
    public void RootOffersTheCardForTheSameSubagentsItRenders()
    {
        var root = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var merged = root.IndexOf("var allSubagentChildren =", StringComparison.Ordinal);
        var availability = root.IndexOf("var detailsHaveContent =", StringComparison.Ordinal);
        Assert.True(merged >= 0 && merged < availability);
        var expression = System.Text.RegularExpressions.Regex.Replace(
            root[availability..root.IndexOf(';', availability)], @"\s+", " ");

        Assert.Contains("|| allSubagentChildren.Count > 0 ||", expression);
        Assert.Contains("details.Sync(detailsPresentation, viewportMeasured ? viewportWidth : null, detailsKnown, detailsHaveContent);", root);
        Assert.Contains("Subagents: allSubagentChildren", root);
    }
}
