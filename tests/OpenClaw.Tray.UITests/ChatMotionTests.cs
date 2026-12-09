using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class ChatMotionTests(UIThreadFixture ui)
{
    private const int ExitHoldMilliseconds = 60_000;
    private const float ShiftPixels = 156.5f;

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

    [Fact]
    public async Task ShiftWhenReserved_EasesFromTheOldPositionOnlyWhenAnimating()
    {
        using var motion = new ChatMotionScope(enabled: true);
        await ui.RunOnUIAsync(async () =>
        {
            var shifted = new Border();
            var still = new Border();
            ui.Container.Children.Add(shifted);
            ui.Container.Children.Add(still);
            try
            {
                Shift(shifted, reserved: false, animate: false);
                Shift(still, reserved: false, animate: false);

                Shift(shifted, reserved: true, animate: true);
                Shift(still, reserved: true, animate: false);
                Assert.Equal(new Vector3(ShiftPixels, 0, 0), shifted.Translation);
                Assert.Equal(Vector3.Zero, still.Translation);

                await ui.YieldToRenderAsync().WaitAsync(TestSupport.RenderedConditionTimeout);
                Assert.Equal(Vector3.Zero, shifted.Translation);

                Shift(shifted, reserved: false, animate: true);
                Assert.Equal(new Vector3(-ShiftPixels, 0, 0), shifted.Translation);
            }
            finally
            {
                ChatMotion.Reset(shifted);
                ChatMotion.Reset(still);
                ui.Container.Children.Remove(shifted);
                ui.Container.Children.Remove(still);
            }
        });
    }

    // Re-applies the extension's callback to the control, as a render of the host would.
    private static void Shift(Border control, bool reserved, bool animate) =>
        ChatMotion.ApplyShift(control, reserved, ShiftPixels, 280, animate);
}
