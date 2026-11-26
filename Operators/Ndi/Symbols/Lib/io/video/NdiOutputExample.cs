using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.io.video;

/// <summary>
/// Sends the camera image as an NDI stream onto the network. The example output shows the same image this op streams, so a receiver elsewhere (or NdiInput on this machine) picks it up by sender name.
/// </summary>
[Guid("8f551b58-8ca0-5a1e-9358-9ade77adbda2")]
internal sealed class NdiOutputExample : Instance<NdiOutputExample>
{
    [Output(Guid = "af418caf-8354-5fe0-8d9b-2039edee0f13", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D> Output = new();
}
