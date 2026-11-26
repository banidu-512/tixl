using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.DataTypes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.io.video;

/// <summary>
/// Captures a monitor of this computer as a live image. Pick the display with [ScreenIndex]; the output updates while content on that screen changes.
/// </summary>
[Guid("a1f0b262-2e18-58c3-a677-0bf0b3f40776")]
internal sealed class ScreenCaptureExample : Instance<ScreenCaptureExample>
{
    [Output(Guid = "35485bc4-1854-536f-b53a-0fb68c291294", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D> Output = new();
}
