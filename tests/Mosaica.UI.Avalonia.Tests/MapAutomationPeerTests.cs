using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Mosaica.UI.Avalonia.Tests;

// C10: the map has a minimal peer, so assistive technology finds it as a named
// map control (not None, in the control and content views). This checks only
// Avalonia's peer contract; what Windows UI Automation shows is checked in a
// real window.
[Collection("AvaloniaHeadless")]
public sealed class MapAutomationPeerTests
{
    [Trait("Category", "E2E")]
    [Fact]
    public Task PeerIsAMapControlWithTheHostNameAndTheEffectiveEnabledState() =>
        Stage1AcceptanceTests.RunOnUiThread(async () =>
        {
            var map = new MapControl();
            AutomationProperties.SetName(map, "Tokyo map");
            var parent = new StackPanel { Children = { new Button { Content = "Before" }, map } };
            var window = new Window { Width = 400, Height = 300, Content = parent };
            try
            {
                window.Show();
                var peer = ControlAutomationPeer.CreatePeerForElement(map);

                Assert.IsType<MapControlAutomationPeer>(peer);
                Assert.Equal(AutomationControlType.Custom, peer.GetAutomationControlType());
                Assert.NotEqual(AutomationControlType.None, peer.GetAutomationControlType());
                Assert.True(peer.IsControlElement());
                Assert.True(peer.IsContentElement());
                Assert.Equal("Tokyo map", peer.GetName());
                Assert.True(peer.IsEnabled());

                parent.IsEnabled = false;
                Assert.False(peer.IsEnabled());
                parent.IsEnabled = true;
                Assert.True(peer.IsEnabled());
                Assert.Same(peer, ControlAutomationPeer.CreatePeerForElement(map));
            }
            finally { window.Close(); await map.DisposeAsync(); }
        });
}
