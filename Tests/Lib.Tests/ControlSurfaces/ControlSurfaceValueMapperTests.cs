#nullable enable
using System;
using Xunit;
using T3.Core.Settings.ControlSurfaces;

namespace Lib.Tests.ControlSurfaces;

public class ControlSurfaceValueMapperTests
{
    [Fact]
    public void Invert_MirrorsTheValueWithinTheBindingRange()
    {
        var binding = CreateBinding(0f, 1f);

        Assert.Equal(0.3f, ControlSurfaceValueMapper.Invert(binding, 0.7f), 4);
        Assert.Equal(1f, ControlSurfaceValueMapper.Invert(binding, 0f), 4);
        Assert.Equal(0f, ControlSurfaceValueMapper.Invert(binding, 1f), 4);
    }

    [Fact]
    public void Invert_ClampsOutOfRangeValuesAndMirrorsAsymmetricRanges()
    {
        var binding = CreateBinding(10f, 20f);
        Assert.Equal(18f, ControlSurfaceValueMapper.Invert(binding, 12f), 4);

        var unit = CreateBinding(0f, 1f);
        Assert.Equal(0f, ControlSurfaceValueMapper.Invert(unit, 1.5f), 4);
        Assert.Equal(1f, ControlSurfaceValueMapper.Invert(unit, -0.5f), 4);
    }

    private static ControlSurfaceBinding CreateBinding(float minimum, float maximum)
    {
        return new ControlSurfaceBinding
        {
            CompositionChildId = Guid.NewGuid(),
            InputId = Guid.NewGuid(),
            Minimum = minimum,
            Maximum = maximum,
            Mode = ControlSurfaceBindingMode.Continuous,
        };
    }
}
