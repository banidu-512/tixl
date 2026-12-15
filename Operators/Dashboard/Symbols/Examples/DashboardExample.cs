using T3.Core.DataTypes;

namespace Dashboard;

/// <summary>
/// Demonstrates the browser dashboard: a Blob image whose Scale, Rotate and Feather parameters are
/// bound to dashboard widgets. The composition settings carry a Control Surfaces layout with one
/// fader per parameter and a knob; the DashboardServer op serves that layout over HTTP when enabled.
/// Tick [Enabled] on the DashboardServer op, then open the dashboard at http://127.0.0.1:44101/
/// (the op's Url output shows the address, and Status explains what is missing when something is).
/// </summary>
[Guid("703c22e8-8619-4aea-926a-1c9535fb5152")]
internal sealed class DashboardExample : Instance<DashboardExample>
{
    [Output(Guid = "1e85da55-62ba-42e4-b2a9-5233d7fa12a4")]
    public readonly Slot<Texture2D> Output = new();
}
