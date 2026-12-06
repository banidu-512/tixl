using T3.Core.DataTypes;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.geometry{
    [Guid("b958e6d7-4b3a-46ba-9b1e-0f17b7ebd31c")]
    internal sealed class SdfToMeshExample : Instance<SdfToMeshExample>
    {
        [Output(Guid = "190ced77-ad3c-4bd6-bdce-cc296fe9e355")]
        public readonly Slot<Texture2D> ColorBuffer = new Slot<Texture2D>();


    }
}
