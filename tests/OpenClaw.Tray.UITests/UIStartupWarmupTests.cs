// The CI warm-up target. scripts/CiUiWarmup.ps1 runs only this test, in its own testhost, before a
// native UI lane, so the first cold load of the Windows App Runtime, WinUI and the test assemblies
// happens outside the 90 s fixture startup budget of the measured run.
//
//   dotnet test tests/OpenClaw.Tray.UITests --no-build --filter "FullyQualifiedName=OpenClaw.Tray.UITests.UIStartupWarmupTests.FixtureStarts"
namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class UIStartupWarmupTests(UIThreadFixture fixture)
{
    [Fact]
    public Task FixtureStarts() => fixture.RunOnUIAsync(() => Assert.NotNull(fixture.TestWindow.Content));
}
