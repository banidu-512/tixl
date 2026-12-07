#nullable enable
using System;

namespace Lib.Utils;

/// <summary>
/// The scan-rate stage's closed search: probe point rates against the wall, grade each corner
/// cut, and converge on the fastest rate whose corners still read clean. Attempt 0 measures the
/// plug's own rate; from there the search climbs (+25%) while clean, walks down (-30%) while
/// dirty, brackets the boundary (last clean rate below, slowest dirty rate above) and bisects
/// it. Six attempts cap the search — the conclusion is the bracket's clean side. The driver
/// persists <see cref="State.MeasuredPps"/> into the bound plugs' rate knob when the capture
/// ends, so the measured speed becomes the plugs' setting.
/// </summary>
public static class ScanRateSearch
{
    /// <summary>Corner cut at or below this fraction of the square's size counts as clean.</summary>
    public const float GoodCut = 0.10f;

    /// <summary>Two consecutive dirty probes within this fraction of each other mean the
    /// measurement has hit its floor: the rate no longer moves the number, so the search keeps
    /// the faster rate of the pair and settles.</summary>
    public const float PlateauTolerance = 0.01f;

    /// <summary>The search walks between these bounds: 2 kpps keeps the square readable even on
    /// very slow scanners; 120 kpps is past every consumer DAC.</summary>
    public const int MinRate = 2000;
    public const int MaxRate = 120000;

    /// <summary>Probe budget: attempt 0 grades the plug's own rate, then climb/down/bisect.
    /// Six attempts at ~4 s each keep stage 1 under half a minute.</summary>
    public const int AttemptCap = 6;

    /// <summary>Seconds each probe soaks before its corner cut is graded.</summary>
    public const float ProbeSeconds = 4.0f;

    public sealed class State
    {
        /// <summary>Probes consumed so far.</summary>
        public int Attempt;

        /// <summary>What attempt 0 probes: the plug's own configured rate.</summary>
        public int BaseRate;

        /// <summary>Fastest clean rate found (0 = none yet).</summary>
        public int LoRate;

        public float LoCut;

        /// <summary>Slowest dirty rate found above the clean side (0 = unbracketed).</summary>
        public int HiRate;

        public float HiCut;

        public bool Done;

        /// <summary>The previous dirty probe's rate and cut - the plateau detector's pair.</summary>
        public int LastDirtyRate;
        public float LastDirtyCut = -1f;

        /// <summary>The conclusion: the fastest clean rate, or 0 when none exists in range
        /// (unreadable square, dirty even at the floor).</summary>
        public int MeasuredPps;

        /// <summary>What to stream next: 0 = the plug's own rate (attempt 0), else the probed
        /// pps; null once the search is done (hold the conclusion rate on the wall).</summary>
        public int? PendingProbe;

        public string Note = string.Empty;
    }

    /// <summary>Arms a fresh search. Attempt 0 always probes the plug's own rate first — the
    /// search never moves a knob it has not measured.</summary>
    public static void Begin(State state, int plugRate)
    {
        state.Attempt = 0;
        state.BaseRate = Math.Clamp(plugRate <= 0 ? 30000 : plugRate, MinRate, MaxRate);
        state.LoRate = 0;
        state.LoCut = 0f;
        state.HiRate = 0;
        state.HiCut = 0f;
        state.Done = false;
        state.MeasuredPps = 0;
        state.PendingProbe = 0;
        state.LastDirtyRate = 0;
        state.LastDirtyCut = -1f;
        state.Note = $"probing the plug's own {state.BaseRate:N0} pps";
    }

    /// <summary>Consumes one attempt's measurement (rate = the pps actually probed: the base
    /// rate when the pending probe is 0) and decides the next probe or the conclusion.</summary>
    public static void Observe(State state, int rate, float cut, bool measured)
    {
        state.Attempt++;

        if (!measured)
        {
            // Unreadable square: one half-rate retry first (slower drawing reads brighter),
            // then bail — detection is an aim/threshold problem, not a rate problem.
            if (state.LoRate == 0)
            {
                if (state.Attempt >= 2)
                {
                    state.Done = true;
                    state.MeasuredPps = 0;
                    state.PendingProbe = null;
                    state.Note = "camera cannot read the square at two rates - check aim, threshold, and that the whole square is in frame";
                    return;
                }

                state.PendingProbe = Math.Max(MinRate, rate * 3 / 5);
                state.Note = "square unreadable - one slower retry (brighter), then bail";
                return;
            }

            // A camera glitch after clean measurements: re-probe the same rate. The attempt cap
            // MUST bound this too - an unbounded wait here (camera blocked mid-capture) would
            // hold the one-button sequence in stage 1 forever, since its window is the search.
            if (state.Attempt >= AttemptCap)
            {
                Finish(state, state.LoRate,
                       $"probe budget reached amid camera glitches - best clean rate {state.LoRate:N0} pps");
                return;
            }

            state.Note = $"camera glitch at {rate:N0} pps - re-probing";
            return;
        }

        if (cut <= GoodCut)
        {
            // Clean: track the fastest clean rate; bisect toward a known-dirty rate, else climb.
            // The plateau detector's dirty pair is reset - it pairs CONSECUTIVE dirty probes
            // only; pairing across a clean measurement could settle on the pair's faster rate
            // while the clean side of the bracket is the real answer.
            state.LastDirtyRate = 0;
            state.LastDirtyCut = -1f;
            if (rate > state.LoRate)
            {
                state.LoRate = rate;
                state.LoCut = cut;
                state.Note = $"{rate:N0} pps clean (corner cut {cut * 100:0.#}%)";
            }
            else
            {
                state.Note = $"{rate:N0} pps clean but not better than {state.LoRate:N0} pps";
            }

            if (state.HiRate > state.LoRate)
            {
                var span = state.HiRate - state.LoRate;
                if (span <= Math.Max(1500, state.LoRate / 8))
                {
                    Finish(state, state.LoRate,
                           $"settled on {state.LoRate:N0} pps (cut {state.LoCut * 100:0.#}%; {state.HiRate:N0} pps cut {state.HiCut * 100:0.#}%)");
                }
                else
                {
                    state.PendingProbe = state.LoRate + span / 2;
                    state.Note = $"{state.Note} - bisecting toward {state.HiRate:N0} pps (cut {state.HiCut * 100:0.#}%)";
                }
            }
            else if (rate < MaxRate)
            {
                state.PendingProbe = Math.Min(MaxRate, rate * 5 / 4);
            }
            else
            {
                Finish(state, state.LoRate, $"{state.LoRate:N0} pps clean - that is the search's ceiling");
            }
        }
        else
        {
            // Dirty: bracket from above, bisect, or walk down while nothing clean exists yet.
            if (rate > state.LoRate && (state.HiRate == 0 || rate < state.HiRate))
            {
                state.HiRate = rate;
                state.HiCut = cut;
            }

            // Plateau detection, only while nothing clean exists yet: when a slower probe stops
            // improving on the previous dirty one, the measurement has hit its floor (camera
            // blur/bloom/exposure dominate; the rate no longer moves the number). Keep the FASTER
            // rate of the pair - it is equally clean as far as the camera can tell - and settle
            // there instead of burning the probe budget walking into a floor that never opens.
            // With a clean rate in hand the bracket logic below is the authority: a plateau
            // between two dirty probes must never outrank a measured-clean rate.
            if (state.LoRate == 0
                && state.LastDirtyCut >= 0f && Math.Abs(cut - state.LastDirtyCut) < PlateauTolerance
                && rate < state.LastDirtyRate)
            {
                Finish(state, state.LastDirtyRate,
                       $"camera floor: corner cut holds ~{cut * 100:0.#}% from {state.LastDirtyRate:N0} pps down - settled there");
                return;
            }
            state.LastDirtyRate = rate;
            state.LastDirtyCut = cut;

            if (state.LoRate > 0 && state.HiRate > state.LoRate)
            {
                var span = state.HiRate - state.LoRate;
                if (span <= Math.Max(1500, state.LoRate / 8))
                {
                    Finish(state, state.LoRate,
                           $"settled on {state.LoRate:N0} pps (cut {state.LoCut * 100:0.#}%; {state.HiRate:N0} pps cut {state.HiCut * 100:0.#}%)");
                }
                else
                {
                    state.PendingProbe = state.LoRate + span / 2;
                    state.Note = $"bisecting between {state.LoRate:N0} pps clean and {state.HiRate:N0} pps dirty";
                }
            }
            else if (rate <= MinRate)
            {
                // Dirty even at the floor: no clean rate exists in range - hardware limit.
                Finish(state, 0, $"corner cut {cut * 100:0.#}% even at the {MinRate:N0} pps floor - scanners past their clean range");
            }
            else
            {
                state.PendingProbe = Math.Max(MinRate, rate * 7 / 10);
                state.Note = $"{rate:N0} pps dirty (corner cut {cut * 100:0.#}%) - probing slower";
            }
        }

        if (!state.Done && state.Attempt >= AttemptCap)
            Finish(state, state.LoRate,
                   state.LoRate > 0
                       ? $"probe budget reached - best clean rate {state.LoRate:N0} pps (cut {state.LoCut * 100:0.#}%)"
                       : "probe budget reached without a clean rate - see earlier attempts");
    }

    private static void Finish(State state, int measuredPps, string note)
    {
        state.Done = true;
        state.MeasuredPps = measuredPps;
        state.PendingProbe = null;
        state.Note = note;
    }

    // Bisect note appended above
}
