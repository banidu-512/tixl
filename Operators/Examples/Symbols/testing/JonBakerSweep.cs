using T3.Core.DataTypes;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Slots;

namespace Examples.testing{
    [Guid("f37c92c1-7a44-4de2-a27b-5d5f4a1f10e2")]
    internal sealed class JonBakerSweep : Instance<JonBakerSweep>
    {
        [Output(Guid = "2550d2e7-2cb8-4da8-86da-383e1117877a")]
        public readonly Slot<Texture2D> Result = new Slot<Texture2D>();
    }
}
