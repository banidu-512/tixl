# VolumeMath Operator

## Overview
Arithmetic between two volumes or between a volume and a constant.

Add, Subtract, Multiply, Divide, Min and Max. With UseConstant off, B participates and voxels missing from either volume read as their background. Division by a value close to zero yields zero.

AKA: add, subtract, multiply, divide, min, max, combine

Tips
- Adding a constant to a signed distance field moves its surface inward; subtracting moves it outward.
- Max of two level sets is their intersection and Min is their union.

## Inputs
- **VdbVolume VolumeA** - The first operand and the grid that defines the result.
- **VdbVolume VolumeB** - The second operand. Ignored when UseConstant is on.
- **int Operation** - Add, Subtract, Multiply, Divide, Min or Max.
- **bool UseConstant** - Use the Constant instead of volume B.
- **float Constant** - The value used as the second operand when UseConstant is on.

## Outputs
- **VdbVolume Result**
