using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using T3.Core.Animation;
using T3.Core.DataTypes;
using T3.Core.DataTypes.Volume;
using T3.Core.DataTypes.Volume.Tools;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Slots;
using T3.Graphics.Compat;

namespace Lib.geometry;

/// <summary>
/// Extracts a polygon mesh from a signed-distance volume texture with marching cubes on the CPU - the
/// counterpart of [MeshToSDF]. The result is ordinary geometry that feeds mesh operators and physics.
/// </summary>
[Guid("577e44db-ec6f-41db-9541-08948bb34b75")]
internal sealed class SdfToMesh : Instance<SdfToMesh>, IStatusProvider
{
    [Output(Guid = "b6244f27-4f82-4e39-a3c4-5c402c0039e6", DirtyFlagTrigger = DirtyFlagTrigger.Always)]
    public readonly Slot<Geometry> Result = new();

    /** Vertex count of the extracted mesh; 0 when no mesh was extracted. */
    [Output(Guid = "67a5ecce-0391-4069-936c-8e1ee9c6d1c1", DirtyFlagTrigger = DirtyFlagTrigger.Always)]
    public readonly Slot<float> Vertices = new();

    /** Increments with each completed extraction; unchanged across frames that kept the cached mesh. */
    [Output(Guid = "59517c03-d336-478c-8b3d-ae7888fc07a7", DirtyFlagTrigger = DirtyFlagTrigger.Always)]
    public readonly Slot<float> Extractions = new();

    public SdfToMesh()
    {
        Result.UpdateAction += Update;
        Vertices.UpdateAction += Update;
        Extractions.UpdateAction += Update;
    }

    private void Update(EvaluationContext context)
    {
        // Like MeshToSDF: every evaluation thread funnels through one lock, and the frame guard inside
        // it keeps multi-output evaluation from running the extraction twice per frame.
        lock (_stateLock)
        {
            if (_lastUpdateFrame == Playback.FrameCount)
                return;

            _lastUpdateFrame = Playback.FrameCount;

            try
            {
                UpdateInternal(context);
            }
            catch (Exception e)
            {
                // An exception escaping into evaluation is fatal to the editor: report and degrade instead.
                SetError($"Update failed: {e.Message}");
                Log.Warning($"{nameof(SdfToMesh)}: update failed: {e}", this);
            }
        }
    }

    private void UpdateInternal(EvaluationContext context)
    {
        if (Refresh.DirtyFlag.IsDirty)
        {
            Refresh.DirtyFlag.Clear();
            _refreshRequested = true;
        }

        var sdf = Sdf.GetValue(context);
        var center = Sanitize(Center.GetValue(context), Vector3.Zero);
        var size = Sanitize(Size.GetValue(context), Vector3.One);
        var isovalue = Isovalue.GetValue(context);
        var autoRefresh = AutoRefresh.GetValue(context);

        if (sdf is not { Srv.IsDisposed: false, Texture: not null })
        {
            ClearResult("Connect an SDF volume, e.g. [MeshToSDF]'s SdfTexture output");
            return;
        }

        var texture = sdf!.Texture!;
        var description = texture.Description;
        var width = description.Width;
        var height = description.Height;
        var depth = description.Depth;
        var voxelCount = (long)width * height * depth;
        if (voxelCount > DenseVolumeToMesh.MaxVoxels)
        {
            ClearResult($"The volume has {voxelCount} voxels; at most {DenseVolumeToMesh.MaxVoxels} are supported");
            return;
        }

        if (description.Format != Format.R16_Float)
        {
            ClearResult($"The volume uses format {description.Format}; only R16_Float is supported");
            return;
        }

        // A new texture, a resized volume or a manual/auto refresh re-reads the volume; box and isovalue
        // changes re-extract from the cached readback so scrubbing them stays cheap.
        var textureChanged = texture != _lastTexture
                             || width != _lastWidth || height != _lastHeight || depth != _lastDepth;
        var boxChanged = DistanceSquared(_lastCenter, center) > 0.0001f
                         || DistanceSquared(_lastSize, size) > 0.0001f
                         || MathF.Abs(_lastIsovalue - isovalue) > 0.0001f;

        // Until the first mesh exists, reads also retry: the upstream bake spreads over frames, so the
        // first read regularly sees the not-yet-baked volume. Once a mesh exists this block only runs on
        // real triggers - a static volume costs nothing per frame.
        var waitingForFirstMesh = !_haveResult && _readAttempts < MaxReadAttempts;
        if (textureChanged || _refreshRequested || autoRefresh || waitingForFirstMesh)
        {
            var refreshWasRequested = _refreshRequested;
            var previousHash = _contentHash;
            if (!TryReadBack(texture, width, height, depth, autoRefresh, out var hash))
                return; // read pending or failed; the trigger state stays alive so the next evaluation completes it

            if (!_haveResult && _contentHash == previousHash)
                _readAttempts++;
            else
                _readAttempts = 0;

            if (refreshWasRequested)
                _readAttempts = 0;
            _refreshRequested = false;
            _lastTexture = texture;
            _lastWidth = width;
            _lastHeight = height;
            _lastDepth = depth;
            _contentHash = hash;

            if (autoRefresh && !refreshWasRequested && !textureChanged && hash == previousHash && !boxChanged)
                return; // volume content, box and isovalue unchanged: keep the extracted mesh
        }
        else if (!boxChanged)
        {
            return; // nothing changed: keep the extracted mesh
        }

        if (_denseValues == null)
            return;

        _lastCenter = center;
        _lastSize = size;
        _lastIsovalue = isovalue;
        ExtractAndPublish(center, size, isovalue, width, height, depth);
    }

    /**
     * Copies the volume into a staging texture and, on a later evaluation, reads the half-precision texels
     * into a dense float grid (x fastest, then y, then z). The copy is recorded in this frame and mapped one
     * frame later, so the GPU has unquestionably finished it before the CPU reads - the same pipelined pattern
     * the depth readback uses. Returns false while the read is pending or on failure; the operator keeps its
     * last extracted mesh in both cases.
     */
    private bool TryReadBack(Texture3D texture, int width, int height, int depth, bool keepPolling, out int hash)
    {
        hash = 0;
        var device = ResourceManager.Device;
        if (device == null)
        {
            SetError("No graphics device");
            return false;
        }

        try
        {
            var context = device.ImmediateContext;
            if (_staging == null || _staging.IsDisposed
                || _staging.Description.Width != width || _staging.Description.Height != height
                || _staging.Description.Depth != depth)
            {
                _staging?.Dispose();
                _staging = Texture3D.CreateTexture3D(new Texture3DDescription
                                                     {
                                                         Width = width,
                                                         Height = height,
                                                         Depth = depth,
                                                         MipLevels = 1,
                                                         Format = Format.R16_Float,
                                                         Usage = ResourceUsage.Staging,
                                                         BindFlags = BindFlags.None,
                                                         CpuAccessFlags = CpuAccessFlags.Read,
                                                         OptionFlags = ResourceOptionFlags.None,
                                                     });
                _awaitingCopy = false; // the fresh staging starts empty; a pending read of it would be meaningless
            }

            var haveFreshData = false;
            if (_awaitingCopy && Playback.FrameCount > _copyFrame)
            {
                // The copy recorded in an earlier frame is unquestionably done; read it now.
                var dataBox = context.MapSubresource(_staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    if (dataBox.DataPointer == IntPtr.Zero)
                    {
                        SetError($"Reading the volume failed (empty mapping, pitches {dataBox.RowPitch}/{dataBox.SlicePitch})");
                        _awaitingCopy = false;
                        return false;
                    }

                    if (_denseValues == null || _denseValues.Length < width * height * depth)
                        _denseValues = new float[width * height * depth];

                    if (_texelBuffer == null || _texelBuffer.Length < width * height * depth)
                        _texelBuffer = new ushort[width * height * depth];

                    // Rows can be padded, and SlicePitch differs per backend (D3D11 reports the depth-slice
                    // stride, Vulkan the whole volume), so derive both strides from RowPitch: depth slices
                    // are RowPitch * Height apart on both.
                    var rowStride = dataBox.RowPitch;
                    var sliceStride = dataBox.RowPitch * height;
                    var required = sliceStride * (depth - 1) + rowStride * (height - 1) + width * 2;
                    for (var z = 0; z < depth; z++)
                    {
                        for (var y = 0; y < height; y++)
                        {
                            var offset = z * sliceStride + y * rowStride;
                            if (offset + width * 2 > required)
                            {
                                SetError($"Reading the volume failed: row ({z},{y}) at {offset} exceeds the mapping ({required} bytes, pitch {dataBox.RowPitch}/{dataBox.SlicePitch})");
                                _awaitingCopy = false;
                                return false;
                            }

                            var source = IntPtr.Add(dataBox.DataPointer, offset);
                            GraphicsUtilities.Read(source, _texelBuffer, z * width * height + y * width, width);
                        }
                    }
                }
                finally
                {
                    context.UnmapSubresource(_staging, 0);
                }

                for (var i = 0; i < width * height * depth; i++)
                    _denseValues[i] = HalfToFloat(_texelBuffer[i]);

                // One-line health check of the volume content (visible at Debug level).
                var min = float.MaxValue;
                var max = float.MinValue;
                var inside = 0;
                for (var i = 0; i < width * height * depth; i++)
                {
                    var v = _denseValues[i];
                    if (v < min) min = v;
                    if (v > max) max = v;
                    if (v < 0f) inside++;
                }
                Log.Debug($"{nameof(SdfToMesh)}: volume min {min:0.###} max {max:0.###}, {(100f * inside / (width * height * depth)):0.#}% inside", this);

                var hashCode = new HashCode();
                hashCode.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_texelBuffer.AsSpan()));
                hash = hashCode.ToHashCode();
                haveFreshData = true;
                _awaitingCopy = false;
            }

            if (keepPolling || !_awaitingCopy)
            {
                // Polling keeps one copy in flight every frame; a one-shot trigger records its first copy.
                context.CopyResource(texture, _staging);
                _copyFrame = Playback.FrameCount;
                _awaitingCopy = true;
            }

            if (!haveFreshData)
                return false;

            return true;
        }
        catch (Exception e)
        {
            SetError($"Reading the volume failed: {e.Message}");
            Log.Warning($"{nameof(SdfToMesh)}: readback failed: {e.Message}", this);
            return false;
        }
    }

    /** Marches the cached volume into a mesh, maps it into the volume's world box and publishes it. */
    private void ExtractAndPublish(Vector3 center, Vector3 size, float isovalue, int width, int height, int depth)
    {
        try
        {
            // The far-field value of MeshToSDF volumes: border caps sit close to the volume's edge.
            const float farField = 1.7320508f;
            var mesh = DenseVolumeToMesh.Extract(_denseValues!, width, height, depth, isovalue, farField);
            _extractions++;
            Extractions.Value = _extractions;
            if (mesh.FaceCount <= 0)
            {
                // Keep the last extracted mesh: the volume can be briefly all-outside while an upstream
                // bake is between its clear and its finalize step, and a transient read must not wipe it.
                SetError($"No surface at isovalue {isovalue:0.###} in the current volume");
                return;
            }

            // Map voxel-index space into the volume's world box, matching how the field shader samples
            // the texture: texel i spans world (boxCorner + i * voxelWorldSize .. +voxelWorldSize).
            var boxCorner = center - size / 2f;
            var voxelWorldSize = new Vector3(size.X / width, size.Y / height, size.Z / depth);
            var positions = mesh.Positions;
            for (var i = 0; i < positions.Length; i++)
            {
                var p = positions[i];
                positions[i] = new Vector3(boxCorner.X + (p.X + 0.5f) * voxelWorldSize.X,
                                           boxCorner.Y + (p.Y + 0.5f) * voxelWorldSize.Y,
                                           boxCorner.Z + (p.Z + 0.5f) * voxelWorldSize.Z);
            }

            // Normals came from index-space gradients; the inverse scale points them back to world.
            var sx = voxelWorldSize.X;
            var sy = voxelWorldSize.Y;
            var sz = voxelWorldSize.Z;
            var normals = mesh.Attributes.GetOrCreate<Vector3>(GeometryAttributeNames.Normal, AttributeDomain.Corner, mesh.CornerCount);
            for (var i = 0; i < normals.Values.Length; i++)
            {
                var n = normals.Values[i];
                n = new Vector3(n.X / sx, n.Y / sy, n.Z / sz);
                var length = n.Length();
                normals.Values[i] = length > 1e-9f ? n / length : Vector3.UnitY;
            }

            Result.Value = MeshGeometryInterop.ToGeometry(mesh);
            Vertices.Value = mesh.Positions.Length;
            _haveResult = true;
            _readAttempts = 0;
            SetError(string.Empty);
            Log.Debug($"{nameof(SdfToMesh)}: extracted {mesh.Positions.Length} vertices / {mesh.FaceCount} faces from {width}x{height}x{depth}", this);
        }
        catch (Exception e)
        {
            Result.Value = null;
            Vertices.Value = 0;
            _haveResult = false;
            SetError($"Extracting the mesh failed: {e.Message}");
            Log.Warning($"{nameof(SdfToMesh)}: extraction failed: {e.Message}", this);
        }
    }

    /** Drops the published mesh and reports the reason through the status bar. */
    private void ClearResult(string message)
    {
        if (_haveResult)
        {
            Result.Value = null;
            Vertices.Value = 0;
            _haveResult = false;
        }

        SetError(message);
    }

    private void SetError(string message)
    {
        if (_lastErrorMessage == message)
            return;

        if (!string.IsNullOrEmpty(message))
            Log.Debug($"{nameof(SdfToMesh)}: {message}", this);
        _lastErrorMessage = message;
    }

    /** Returns the vector only when all components are finite, otherwise the fallback. */
    private static Vector3 Sanitize(Vector3 value, Vector3 fallback)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) ? value : fallback;

    /** Same conversion as the VDB loader: half-precision texel to float distance. */
    private static float HalfToFloat(ushort half)
    {
        var sign = (uint)(half & 0x8000) << 16;
        var exponent = (half & 0x7C00) >> 10;
        var mantissa = half & 0x03FF;

        uint bits;
        if (exponent == 0)
        {
            if (mantissa == 0)
            {
                bits = sign;
            }
            else
            {
                var e = 0;
                do
                {
                    e++;
                    mantissa <<= 1;
                } while ((mantissa & 0x0400) == 0);
                mantissa &= 0x03FF;
                bits = sign | ((uint)(113 - e) << 23) | ((uint)mantissa << 13);
            }
        }
        else if (exponent == 31)
        {
            bits = sign | 0x47000000u | ((uint)mantissa << 13);
        }
        else
        {
            bits = sign | ((uint)(exponent + 112) << 23) | ((uint)mantissa << 13);
        }

        return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
    }

    private static float DistanceSquared(Vector3 a, Vector3 b)
    {
        var d = a - b;
        return d.X * d.X + d.Y * d.Y + d.Z * d.Z;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        lock (_stateLock)
        {
            _staging?.Dispose();
            _staging = null;
            _denseValues = null;
            _texelBuffer = null;
        }

        base.Dispose(disposing);
    }

    #region Implementation of IStatusProvider
    IStatusProvider.StatusLevel IStatusProvider.GetStatusLevel() =>
        string.IsNullOrEmpty(_lastErrorMessage) ? IStatusProvider.StatusLevel.Success : IStatusProvider.StatusLevel.Warning;

    string IStatusProvider.GetStatusMessage() => _lastErrorMessage ?? string.Empty;

    /** Polled from the UI thread without the lock - volatile so the latest value is visible. */
    private volatile string _lastErrorMessage = string.Empty;
    #endregion

    private readonly object _stateLock = new();
    private int _lastUpdateFrame = -1;
    private bool _refreshRequested;
    private bool _haveResult;
    private float _extractions;
    private bool _awaitingCopy;
    private int _copyFrame = -1;
    private int _readAttempts;

    /**
     * How often the operator re-reads a volume that never produced a surface. Bounds the wait-for-bake
     * retry loop: MeshToSDF spreads its bake over frames, a volume that genuinely has no surface at the
     * isovalue must not spin readbacks forever. A manual Refresh or AutoRefresh resets the budget.
     */
    private const int MaxReadAttempts = 90;

    private Texture3D _staging;
    private float[] _denseValues;
    private ushort[] _texelBuffer;
    private int _contentHash;

    private Texture3D _lastTexture;
    private int _lastWidth = -1;
    private int _lastHeight = -1;
    private int _lastDepth = -1;
    private Vector3 _lastCenter = new(float.NaN, float.NaN, float.NaN);
    private Vector3 _lastSize = new(float.NaN, float.NaN, float.NaN);
    private float _lastIsovalue = float.NaN;

    [Input(Guid = "add70019-a152-43c2-b260-b069c2474751")]
    public readonly InputSlot<Texture3dWithViews> Sdf = new();

    [Input(Guid = "94b465ae-88e4-4ab3-9fbd-f2ca407e5067")]
    public readonly InputSlot<Vector3> Center = new();

    [Input(Guid = "88fb0ba6-ec93-4ddb-af9c-12a06d587bae")]
    public readonly InputSlot<Vector3> Size = new();

    /** The distance at which the surface sits; 0 is the volume's own surface. */
    [Input(Guid = "f182842a-cfab-404e-89e1-094b5f1d3aaf")]
    public readonly InputSlot<float> Isovalue = new();

    /** Re-reads the volume and re-extracts the mesh once. */
    [Input(Guid = "e8b8f3ca-752e-410a-bebd-0f56381705a0")]
    public readonly InputSlot<bool> Refresh = new();

    /** When enabled, re-reads the volume every frame and re-extracts on change. Off by default: pulse Refresh instead, so a static volume costs nothing per frame. */
    [Input(Guid = "ede625d8-b929-4360-a980-b8bc1fb7d78c")]
    public readonly InputSlot<bool> AutoRefresh = new(false);
}
