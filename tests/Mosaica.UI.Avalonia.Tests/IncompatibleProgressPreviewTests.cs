using Xunit;

namespace Mosaica.UI.Avalonia.Tests;

// Focused selection-policy regression. Native ownership/reentry is separately
// exercised by the existing preview path and the manual B1/B2 observation.
[Collection("AvaloniaHeadless")]
public sealed class IncompatibleProgressPreviewTests
{
    [Theory]
    [InlineData(false, true, 1, false, true)]
    [InlineData(false, true, 990, false, true)]
    [InlineData(true, true, 990, false, false)]
    [InlineData(false, false, 990, false, false)]
    [InlineData(false, true, 0, false, false)]
    [InlineData(false, true, -1, false, false)]
    [InlineData(false, true, 990, true, false)]
    public Task CurrentNonemptyStationaryIncompatibleCandidateReplacesOnlyOldPreview(
        bool panning, bool current, int richness, bool compatible, bool expected)
        => Stage1AcceptanceTests.RunOnUiThread(() =>
    {
        Assert.Equal(expected, MapControl.ShouldReplaceIncompatibleProgressPreview(
            panning, current, richness, compatible));
        return Task.CompletedTask;
    });
}
