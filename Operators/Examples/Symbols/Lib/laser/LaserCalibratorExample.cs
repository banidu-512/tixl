using T3.Core.DataTypes;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Slots;

namespace Examples.Lib.laser
{
    [Guid("6d5c8f2a-1e47-4c63-9a2b-5d84e3f0b7c1")]
    internal sealed class LaserCalibratorExample : Instance<LaserCalibratorExample>
    {
        [Output(Guid = "4dd41b09-4f73-4e00-8a3f-9a771dc806ff")]
        public readonly Slot<StructuredList> LaserFrame = new Slot<StructuredList>();
    }
}