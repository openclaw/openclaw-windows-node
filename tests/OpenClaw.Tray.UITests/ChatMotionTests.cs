using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class ChatMotionTests(UIThreadFixture ui)
{
    private const int ExitHoldMilliseconds = 60_000;

    [Fact]
    public async Task ExitInvalidatesAQueuedEntranceCallback()
    {
        using var motion = new ChatMotionScope(enabled: true);
        await ui.RunOnUIAsync(async () =>
        {
            var control = new Border();
            ui.Container.Children.Add(control);
            try
            {
                var exitOffset = new Vector3(320, 0, 0);
                var completed = false;
                ChatMotion.EnterFrom(control, new Vector3(150, 0, 0), 280, fade: true);
                ChatMotion.ExitTo(control, exitOffset, ExitHoldMilliseconds, () => completed = true);
                await ui.YieldToRenderAsync().WaitAsync(TestSupport.RenderedConditionTimeout);

                Assert.Equal(exitOffset, control.Translation);
                Assert.Equal(0d, control.Opacity);
                Assert.False(completed);
            }
            finally
            {
                ChatMotion.Reset(control);
                ui.Container.Children.Remove(control);
            }
        });
    }
}
