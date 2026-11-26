using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.io.video;

/// <summary>
/// Sends the camera image as an OMT stream, for example to OMTPunker. The example output shows the same image this op streams.
/// </summary>
[Guid("94db775c-9c57-550e-b515-16fdff9d2813")]
internal sealed class OmtOutputExample : Instance<OmtOutputExample>
{
    [Output(Guid = "209ef1ce-164e-5fd7-b3dd-920755efdc49", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D> Output = new();
}
