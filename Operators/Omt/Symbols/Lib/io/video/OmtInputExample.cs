using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.io.video;

/// <summary>
/// Receives an OMT marker-tracking stream and outputs its live image, so projector-camera alignment data from an OMT sender can be used inside the graph. Pick the sender with [SourceName].
/// </summary>
[Guid("b4ceaa76-53e0-50b1-933c-aae7f09742c4")]
internal sealed class OmtInputExample : Instance<OmtInputExample>
{
    [Output(Guid = "507f7e59-81ae-595d-bbfd-6c73d87c1d4d", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D> Output = new();
}
