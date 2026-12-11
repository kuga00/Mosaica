using Avalonia.Automation.Peers;

namespace Mosaica.UI.Avalonia;

/// <summary>
/// The minimal automation peer of <see cref="MapControl"/>: it lets assistive
/// technology find the map as a named control in the control and content views.
/// Only the role is set here; the name comes from <c>AutomationProperties.Name</c>
/// and the enabled state, control/content membership come from
/// <see cref="ControlAutomationPeer"/>. No patterns and no child elements.
/// </summary>
internal sealed class MapControlAutomationPeer : ControlAutomationPeer
{
    public MapControlAutomationPeer(MapControl owner)
        : base(owner)
    {
    }

    // A map is not one of the predefined control types; UI Automation asks such
    // controls to use Custom together with a localized control type.
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

    protected override string GetLocalizedControlTypeCore() => "map";
}
