#nullable enable
using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using T3.Serialization;

namespace T3.Core.Output;

/// <summary>
/// How a routed laser camera turns its captured scene into laser points - dwell on dots, edge
/// density, crease, culling, depth lift and vectorization. These knobs describe the point data,
/// not the camera, so they live on the laser output and are edited in the Output Setup's Content
/// section. The camera reads the routed output's settings when the output driver pulls it.
///
/// Stored per output so two outputs can route the same scene at different densities, and so the
/// whole laser configuration is one setup file. Values match the former camera inputs, so existing
/// setups keep drawing the same frame after the move.
/// </summary>
public sealed class LaserContentSettings
{
    public int DotDwellPoints = 8;

    /// <summary>Largest gap in working pixels a wireframe or line segment is resampled at. Lower =
    /// denser, smoother lines; higher = a lighter frame.</summary>
    public float MaxEdgeStep = 4000f;

    /// <summary>Minimum angle in degrees between a mesh edge's faces for the edge to be drawn.</summary>
    public float CreaseAngle = 1f;

    /// <summary>0 = hide back edges, 1 = all edges (x-ray), 2 = cull front edges.</summary>
    public int CullMode;

    /// <summary>Desired lit samples per frame (0 = off). The pipeline derives the drawing speed
    /// that lands closest to this count, so density follows the scan budget instead of a fixed
    /// step. Blanking and endpoint repeats are reserved from the same budget. 1500 lands a
    /// comfortable ~25 fps at the 30 kpps default rate - dense enough for smooth curves,
    /// light enough that the scanners stay sharp.</summary>
    public int TargetPointCount = 1500;

    /// <summary>Lit repeats of the first and last sample of every drawn path (0 = off): the
    /// ofxIlda endCount. Gives the scanners time to settle where a stroke starts and stops, so
    /// open paths do not fade in or stop short. 2 is the reference starting point.</summary>
    public int EndpointRepeatPoints = 2;

    /// <summary>Blank samples appended after every drawn path (0 = off): the ofxIlda blankCount
    /// exit half. Jump blanking still applies on top; this only makes a path end explicitly
    /// dark even when the next path is close. 2 keeps ghost strokes off between paths.</summary>
    public int PathBlanks = 2;

    /// <summary>Geometry smoothing passes per path (0 = off). Endpoints stay put; corners soften
    /// with every pass, so keep this low on faceted content.</summary>
    public int SmoothAmount;

    /// <summary>Geometry simplification tolerance in ILDA units (0 = off): samples closer than
    /// this to the line through their neighbours are dropped. Resampling then restores an even
    /// spacing, so vectorised or dense content costs fewer points without changing its shape.</summary>
    public float SimplifyTolerance;

    /// <summary>Shortest lit path to keep, in ILDA units (0 = keep every path). Shorter runs are
    /// noise specks - a stray dot the eye reads as dirt, not drawing - and are dropped.
    /// 300 ILDA units ≈ 0.5% of the field: specks go, real strokes stay.</summary>
    public float MinPathLength = 300f;

    /// <summary>Longest lit path to keep, in ILDA units (0 = no limit). Long runs can be split
    /// by dropping them, which reads as a deliberate filter, not as a broken stroke.</summary>
    public float MaxPathLength;

    /// <summary>Most lit paths per frame (0 = no limit): the frame budget. Applied after the
    /// length filter, keeping the longest paths by default.</summary>
    public int MaxPathCount;

    /// <summary>0 = keep the longest paths, 1 = keep the shortest, when <see cref="MaxPathCount"/>
    /// limits the frame.</summary>
    public int PathLimitMode;

    /// <summary>Minimum samples in every lit path (0 or 1 = off, clamped to 64). Short paths are
    /// resampled up to it so the scanner does not rush through them - a two-sample dash draws
    /// dim and can be skipped.</summary>
    public int MinPathPoints;

    /// <summary>Samples over which a path fades in to full intensity (0 = off, clamped to 32):
    /// the soft end a laser pen has when it starts moving.</summary>
    public int PathFadeInPoints;

    /// <summary>Samples over which a path fades out (0 = off, clamped to 32).</summary>
    public int PathFadeOutPoints;

    public bool DepthLiftCapture;
    public int DepthLiftResolution = 160;
    public int DepthLiftStride = 2;

    /// <summary>Drop wireframe and line samples that lie behind the rendered scene: the camera
    /// renders the scene's depth from its own lens and every sample deeper than the front surface
    /// at its pixel is culled, so a cube hides the lines behind it instead of drawing everything
    /// x-ray. Costs one small offscreen render and a depth readback per pump when on.</summary>
    public bool OccludeWithDepth;

    /// <summary>Depth pass resolution for occlusion (64..1024). Higher resolves silhouettes
    /// against thin lines more precisely, at the cost of the readback.</summary>
    public int OcclusionResolution = 256;

    /// <summary>Depth tolerance for occlusion, in D3D depth units (0..1): raise it if a surface's
    /// own edges vanish (self-occlusion from depth quantization), lower it if distant lines leak
    /// through near surfaces. The default suits the 0.01..1000 clip range, where a scene-sized gap
    /// compresses to ~0.0006 of depth.</summary>
    public float OcclusionBias = 0.00005f;

    public int VectorizeMode;
    public int VectorizeResolution = 256;
    public float VectorizeThreshold = 0.2f;
    public float VectorizePointSpacing = 4f;
    public int VectorizeEndRepeat = 2;
    public float VectorizeInFade;
    public float VectorizeOutFade;
    public float VectorizeMinPathLength;
    public float VectorizeMaxPathLength;
    public int VectorizeMaxPaths = 256;
    public int VectorizeDenoise = 2;
    public int VectorizePathLimitMode;
    /// <summary>Traced points take their color from the rendered scene. On by default: carrying the
    /// render's colors is the point of tracing raster content; untick for a white frame.</summary>
    public bool VectorizeUseColor = true;
    public float VectorizeBrightness = 1f;

    public LaserContentSettings Clone()
    {
        return (LaserContentSettings)MemberwiseClone();
    }

    public void WriteToJson(JsonTextWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteValue("DotDwellPoints", DotDwellPoints);
        writer.WriteValue("MaxEdgeStep", MaxEdgeStep);
        writer.WriteValue("CreaseAngle", CreaseAngle);
        writer.WriteValue("CullMode", CullMode);
        writer.WriteValue("TargetPointCount", TargetPointCount);
        writer.WriteValue("EndpointRepeatPoints", EndpointRepeatPoints);
        writer.WriteValue("PathBlanks", PathBlanks);
        writer.WriteValue("SmoothAmount", SmoothAmount);
        writer.WriteValue("SimplifyTolerance", SimplifyTolerance);
        writer.WriteValue("MinPathLength", MinPathLength);
        writer.WriteValue("MaxPathLength", MaxPathLength);
        writer.WriteValue("MaxPathCount", MaxPathCount);
        writer.WriteValue("PathLimitMode", PathLimitMode);
        writer.WriteValue("MinPathPoints", MinPathPoints);
        writer.WriteValue("PathFadeInPoints", PathFadeInPoints);
        writer.WriteValue("PathFadeOutPoints", PathFadeOutPoints);
        writer.WriteValue("DepthLiftCapture", DepthLiftCapture);
        writer.WriteValue("DepthLiftResolution", DepthLiftResolution);
        writer.WriteValue("DepthLiftStride", DepthLiftStride);
        writer.WriteValue("OccludeWithDepth", OccludeWithDepth);
        writer.WriteValue("OcclusionResolution", OcclusionResolution);
        writer.WriteValue("OcclusionBias", OcclusionBias);
        writer.WriteValue("VectorizeMode", VectorizeMode);
        writer.WriteValue("VectorizeResolution", VectorizeResolution);
        writer.WriteValue("VectorizeThreshold", VectorizeThreshold);
        writer.WriteValue("VectorizePointSpacing", VectorizePointSpacing);
        writer.WriteValue("VectorizeEndRepeat", VectorizeEndRepeat);
        writer.WriteValue("VectorizeInFade", VectorizeInFade);
        writer.WriteValue("VectorizeOutFade", VectorizeOutFade);
        writer.WriteValue("VectorizeMinPathLength", VectorizeMinPathLength);
        writer.WriteValue("VectorizeMaxPathLength", VectorizeMaxPathLength);
        writer.WriteValue("VectorizeMaxPaths", VectorizeMaxPaths);
        writer.WriteValue("VectorizeDenoise", VectorizeDenoise);
        writer.WriteValue("VectorizePathLimitMode", VectorizePathLimitMode);
        writer.WriteValue("VectorizeUseColor", VectorizeUseColor);
        writer.WriteValue("VectorizeBrightness", VectorizeBrightness);
        writer.WriteEndObject();
    }

    public static LaserContentSettings ReadFromJson(JToken token)
    {
        var defaults = new LaserContentSettings();
        return new LaserContentSettings
                   {
                       DotDwellPoints = token.ReadValueSafe("DotDwellPoints", defaults.DotDwellPoints),
                       MaxEdgeStep = token.ReadValueSafe("MaxEdgeStep", defaults.MaxEdgeStep),
                       CreaseAngle = token.ReadValueSafe("CreaseAngle", defaults.CreaseAngle),
                       CullMode = token.ReadValueSafe("CullMode", defaults.CullMode),
                       TargetPointCount = token.ReadValueSafe("TargetPointCount", defaults.TargetPointCount),
                       EndpointRepeatPoints = token.ReadValueSafe("EndpointRepeatPoints", defaults.EndpointRepeatPoints),
                       PathBlanks = token.ReadValueSafe("PathBlanks", defaults.PathBlanks),
                       SmoothAmount = token.ReadValueSafe("SmoothAmount", defaults.SmoothAmount),
                       SimplifyTolerance = token.ReadValueSafe("SimplifyTolerance", defaults.SimplifyTolerance),
                       MinPathLength = token.ReadValueSafe("MinPathLength", defaults.MinPathLength),
                       MaxPathLength = token.ReadValueSafe("MaxPathLength", defaults.MaxPathLength),
                       MaxPathCount = token.ReadValueSafe("MaxPathCount", defaults.MaxPathCount),
                       PathLimitMode = token.ReadValueSafe("PathLimitMode", defaults.PathLimitMode),
                       MinPathPoints = token.ReadValueSafe("MinPathPoints", defaults.MinPathPoints),
                       PathFadeInPoints = token.ReadValueSafe("PathFadeInPoints", defaults.PathFadeInPoints),
                       PathFadeOutPoints = token.ReadValueSafe("PathFadeOutPoints", defaults.PathFadeOutPoints),
                       DepthLiftCapture = token.ReadValueSafe("DepthLiftCapture", defaults.DepthLiftCapture),
                       DepthLiftResolution = token.ReadValueSafe("DepthLiftResolution", defaults.DepthLiftResolution),
                       DepthLiftStride = token.ReadValueSafe("DepthLiftStride", defaults.DepthLiftStride),
                       OccludeWithDepth = token.ReadValueSafe("OccludeWithDepth", defaults.OccludeWithDepth),
                       OcclusionResolution = token.ReadValueSafe("OcclusionResolution", defaults.OcclusionResolution),
                       OcclusionBias = token.ReadValueSafe("OcclusionBias", defaults.OcclusionBias),
                       VectorizeMode = token.ReadValueSafe("VectorizeMode", defaults.VectorizeMode),
                       VectorizeResolution = token.ReadValueSafe("VectorizeResolution", defaults.VectorizeResolution),
                       VectorizeThreshold = token.ReadValueSafe("VectorizeThreshold", defaults.VectorizeThreshold),
                       VectorizePointSpacing = token.ReadValueSafe("VectorizePointSpacing", defaults.VectorizePointSpacing),
                       VectorizeEndRepeat = token.ReadValueSafe("VectorizeEndRepeat", defaults.VectorizeEndRepeat),
                       VectorizeInFade = token.ReadValueSafe("VectorizeInFade", defaults.VectorizeInFade),
                       VectorizeOutFade = token.ReadValueSafe("VectorizeOutFade", defaults.VectorizeOutFade),
                       VectorizeMinPathLength = token.ReadValueSafe("VectorizeMinPathLength", defaults.VectorizeMinPathLength),
                       VectorizeMaxPathLength = token.ReadValueSafe("VectorizeMaxPathLength", defaults.VectorizeMaxPathLength),
                       VectorizeMaxPaths = token.ReadValueSafe("VectorizeMaxPaths", defaults.VectorizeMaxPaths),
                       VectorizeDenoise = token.ReadValueSafe("VectorizeDenoise", defaults.VectorizeDenoise),
                       VectorizePathLimitMode = token.ReadValueSafe("VectorizePathLimitMode", defaults.VectorizePathLimitMode),
                       VectorizeUseColor = token.ReadValueSafe("VectorizeUseColor", defaults.VectorizeUseColor),
                       VectorizeBrightness = token.ReadValueSafe("VectorizeBrightness", defaults.VectorizeBrightness),
                   };
    }
}
