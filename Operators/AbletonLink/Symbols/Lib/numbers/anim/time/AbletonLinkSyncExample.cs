using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.numbers.anim.time;

/// <summary>
/// Syncs to an Ableton Link session: [Output] carries the beat phase selected with [OutputType], [Tempo] the shared beats per minute. With [AutoConnect] on, the op joins the Link session that any Link-enabled application on this network hosts.
/// </summary>
[Guid("3be90d79-d6c1-5ec5-b925-3a54e11527dc")]
internal sealed class AbletonLinkSyncExample : Instance<AbletonLinkSyncExample>
{
    [Output(Guid = "410e87bc-1988-50f1-ac1a-708166f7146b", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> Output = new();
}
