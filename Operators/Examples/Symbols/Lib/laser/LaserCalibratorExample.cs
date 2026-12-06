using T3.Core.DataTypes;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.laser
{
    [Guid("6d5c8f2a-1e47-4c63-9a2b-5d84e3f0b7c1")]
    internal sealed class LaserCalibratorExample : Instance<LaserCalibratorExample>
    {
        [Output(Guid = "7c8d9e0f-2a3b-4c5d-8e6f-9a0b1c2d3e4f")]
        public readonly Slot<StructuredList> LaserFrame = new Slot<StructuredList>();
    }
}