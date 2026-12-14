using T3.Core.Settings.ControlSurfaces;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceLearnMapperTests
{
    [Fact]
    public void Plan_FloatInputCreatesAContinuousFaderAroundTheCurrentValue()
    {
        var plan = ControlSurfaceLearnMapper.Plan(ControlSurfaceLearnMapper.LearnValueType.Float, 0.4f, "Transform/Scale");

        Assert.NotNull(plan);
        Assert.Equal(ControlSurfaceControlType.Fader, plan.Type);
        Assert.Equal(ControlSurfaceBindingMode.Continuous, plan.Mode);
        Assert.Equal(3, plan.Width);
        Assert.Equal(2, plan.Height);
        Assert.True(plan.Minimum <= 0f);
        Assert.True(plan.Maximum >= 1f);
        Assert.Equal("Scale", plan.Label);
    }

    [Fact]
    public void Plan_NegativeCurrentValueExpandsTheFaderRange()
    {
        var plan = ControlSurfaceLearnMapper.Plan(ControlSurfaceLearnMapper.LearnValueType.Float, -2.5f, "Volume");

        Assert.NotNull(plan);
        Assert.True(plan.Minimum <= -2.5f);
        Assert.True(plan.Maximum >= 1f);
    }

    [Fact]
    public void Plan_BoolInputCreatesAToggle()
    {
        var plan = ControlSurfaceLearnMapper.Plan(ControlSurfaceLearnMapper.LearnValueType.Bool, 0f, "Freeze");

        Assert.NotNull(plan);
        Assert.Equal(ControlSurfaceControlType.Toggle, plan.Type);
        Assert.Equal(ControlSurfaceBindingMode.Toggle, plan.Mode);
        Assert.Equal(2, plan.Width);
        Assert.Equal(2, plan.Height);
        Assert.Equal(0f, plan.Minimum);
        Assert.Equal(1f, plan.Maximum);
        Assert.Equal("Freeze", plan.Label);
    }

    [Fact]
    public void Plan_EmptyInputNameFallsBackToControl()
    {
        var plan = ControlSurfaceLearnMapper.Plan(ControlSurfaceLearnMapper.LearnValueType.Float, 0.5f, "   ");

        Assert.NotNull(plan);
        Assert.Equal("Control", plan.Label);
    }

    [Theory]
    [InlineData("", "Control")]
    [InlineData("Scale", "Scale")]
    [InlineData("Transform/Scale", "Scale")]
    [InlineData("Transform/Nested/Scale", "Scale")]
    [InlineData("Transform/", "Control")]
    public void ShortenInputName_KeepsOnlyTheLastPathSegment(string inputName, string expected)
    {
        Assert.Equal(expected, ControlSurfaceLearnMapper.ShortenInputName(inputName));
    }
}
