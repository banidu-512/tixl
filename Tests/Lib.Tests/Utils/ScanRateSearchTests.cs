using System;
using Lib.Utils;
using Xunit;

namespace Lib.Tests.Utils;

/// <summary>
/// The scan-rate search's probe ladder against scripted wall behaviour: each test plays the part
/// of the wall (corner cut as a function of rate), feeds Observe() until Done, and grades the
/// conclusion — the fastest clean rate, the bracket, and the bail-outs.
/// </summary>
public sealed class ScanRateSearchTests
{
    private static ScanRateSearch.State RunSearch(Func<int, (float cut, bool measured)> wall,
                                                  int plugRate = 30000)
    {
        var state = new ScanRateSearch.State();
        ScanRateSearch.Begin(state, plugRate);
        var guard = 0;
        while (!state.Done && guard++ < 12)
        {
            var rate = state.PendingProbe is { } p && p > 0 ? p : state.BaseRate;
            var (cut, measured) = wall(rate);
            ScanRateSearch.Observe(state, rate, cut, measured);
        }

        return state;
    }

    [Fact]
    public void CleanBase_ClimbsThenBisects_ToTheBoundary()
    {
        // Cut grows with rate; the 10% line sits at ~33 kpps - the search must bracket it.
        float Cut(int r) => 0.15f * r / 50000f;
        var state = RunSearch(r => (Cut(r), true));

        Assert.True(state.Done);
        Assert.InRange(state.MeasuredPps, 30000, 33500);
        Assert.True(state.HiRate > state.LoRate);
        Assert.True(state.LoCut <= ScanRateSearch.GoodCut);
        Assert.True(state.HiCut > ScanRateSearch.GoodCut);
    }

    [Fact]
    public void DirtyBase_WalksDown_ThenConverges()
    {
        // The plug's rate is already too fast: cut crosses 10% at 15 kpps.
        float Cut(int r) => 0.20f * r / 30000f;
        var state = RunSearch(r => (Cut(r), true));

        Assert.True(state.Done);
        Assert.InRange(state.MeasuredPps, 10000, 15000);
        Assert.True(state.LoRate > ScanRateSearch.MinRate);
    }

    [Fact]
    public void Unreadable_BailsOutAfterTwoProbes()
    {
        var state = RunSearch(_ => (0f, false));
        Assert.True(state.Done);
        Assert.Equal(0, state.MeasuredPps);
        Assert.Equal(2, state.Attempt);
    }

    [Fact]
    public void CameraFloor_PlateauSettlesAtTheFasterRate()
    {
        // The live rig's shape: 25k dirty at 28%, then the measurement floor flattens every
        // slower probe at ~14%. The search must settle at the plateau's faster rate instead of
        // burning the budget walking into a floor that never opens.
        float Cut(int r) => r >= 25000 ? 0.28f : 0.14f + (r % 7) * 0.0004f;
        var state = RunSearch(r => (Cut(r), true), plugRate: 25000);

        Assert.True(state.Done);
        Assert.Equal(17500, state.MeasuredPps);
        Assert.Contains("camera floor", state.Note);
    }

    [Fact]
    public void CleanBetweenDirty_DoesNotPlateauAcrossTheClean()
    {
        // A clean measurement must break the plateau pair: 30k dirty, 21k clean, 25.5k dirty
        // again - the detector must NOT settle on 30k (measured dirty) while 21k is known
        // clean; the bracket bisects instead.
        float Cut(int r) => r >= 25000 ? 0.195f : r >= 15000 ? 0.08f : 0.2f;
        var state = RunSearch(r => (Cut(r), true));

        Assert.True(state.Done);
        Assert.True(state.MeasuredPps < 25000,
                    $"settled on {state.MeasuredPps} - a rate measured dirty must not win while a clean rate is bracketed");
        Assert.True(state.LoCut <= ScanRateSearch.GoodCut);
    }

    [Fact]
    public void SlowlyImprovingDirty_SettlesAtThePlateau()
    {
        // Cut falls as the rate falls but stays above the line everywhere - and the per-step
        // improvement shrinks, so the walk eventually cannot distinguish neighbours. The search
        // settles at the plateau's faster rate: as clean as anything slower, as far as the
        // camera can tell.
        float Cut(int r) => 0.2f + 0.3f * r / 120000f;
        var state = RunSearch(r => (Cut(r), true));
        Assert.True(state.Done);
        Assert.True(state.MeasuredPps > ScanRateSearch.MinRate);
        Assert.Contains("camera floor", state.Note);
    }

    [Fact]
    public void AttemptCap_RetainsBestCleanRate()
    {
        // Boundary at 36 kpps: the ladder spends its budget climbing and bisecting; the
        // conclusion is the clean side of the bracket, never a dirty rate.
        float Cut(int r) => 0.12f * r / 36000f;
        var state = RunSearch(r => (Cut(r), true));

        Assert.True(state.Done);
        Assert.True(state.MeasuredPps > 0);
        Assert.True(state.LoCut <= ScanRateSearch.GoodCut);
        Assert.True(state.HiRate == 0 || state.HiCut > ScanRateSearch.GoodCut);
    }
}
