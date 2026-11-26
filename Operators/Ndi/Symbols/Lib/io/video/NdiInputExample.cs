using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.io.video;

/// <summary>
/// Receives an NDI video stream from the network and outputs its live image. Pick a source with [SourceName] once another NDI sender (another TiXL, OBS, an NDI camera) is running on the LAN.
/// </summary>
[Guid("cb37c6e7-ca91-5f96-92fa-3066ef28dd48")]
internal sealed class NdiInputExample : Instance<NdiInputExample>
{
    [Output(Guid = "451196c4-28dd-5a00-a980-705d4984e349", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D> Output = new();
}
