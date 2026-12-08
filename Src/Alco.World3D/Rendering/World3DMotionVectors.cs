using Alco.Graphics;
using Alco.Rendering;

namespace Alco.World3D;

public sealed partial class World3DScene
{
    private readonly Dictionary<int, World3DInstanceSpatialGpu?> _motionChanges = [];
    private World3DView? _submittedMotionView;
    private Texture? _recordedMotionTarget;
    private GBufferMotionHistory _frameMotion;

    /// <summary>Whether the last recording was a world frame with a matching previously submitted view, regardless of per-pixel visibility.</summary>
    public bool LastRecordedMotionHistoryValid { get; private set; }

    /// <summary>Invalidates the next motion-vector frame after a camera cut or a discontinuous view change.</summary>
    public void ResetMotionVectorHistory()
    {
        BeginEdit();
        _submittedMotionView = null;
        _motionChanges.Clear();
    }

    private bool IsMotionTargetValid(Texture texture, Extent2D viewport) =>
        _system.OwnsTexture(texture) && texture.Desc is
        {
            Type: TextureType.TwoD,
            Format: MotionVectorUtility.TargetFormat,
            SampleCount: 1,
            LayerCount: 1,
            MipLevels: 1,
        } desc && desc.Extent.Equals(new Extent3D(viewport.X, viewport.Y, 1)) &&
        (desc.Usage & (TextureUsage.ColorAttachment | TextureUsage.Sampled)) == (TextureUsage.ColorAttachment | TextureUsage.Sampled);

    private void ReconcileMotionVectors(bool submitted)
    {
        _recordedMotionTarget = null;
        if (!submitted || !_recordedWorld)
            return;

        _submittedMotionView = _recordedView;
        _motionChanges.Clear();
    }

    private void TrackMotionChange(int slot, InstanceEntry previous, InstanceEntry current, bool reset)
    {
        if (!_submittedMotionView.HasValue)
            return;

        if (reset)
            _motionChanges[slot] = null;
        else if (previous.Description.Transform != current.Description.Transform)
            _motionChanges.TryAdd(slot, previous.Spatial);
    }

    private void InvalidateMotionSlots(HashSet<int> slots)
    {
        if (!_submittedMotionView.HasValue)
            return;

        foreach (int slot in slots)
            _motionChanges[slot] = null;
    }

    private bool PrepareMotionVectors(RenderContext context)
    {
        if (_submittedMotionView is not World3DView previous ||
            previous.ViewportSizeInvSize != _recordedView.ViewportSizeInvSize)
            return false;
        if (_frameDrawSlots == 0)
            return true;

        _stagingViews.Add(previous);
        uint previousViewPlusOne = (uint)_stagingViews.Count;
        if (_motionChanges.Count == 0)
        {
            _frameMotion = new(previousViewPlusOne, default, default);
            return true;
        }

        // Slot 0 means unchanged pose; the maximum index means no prior surface.
        Span<uint> slots = context.AllocateTransient<uint>(_instances.End, out BufferSlice slotBuffer);
        slots.Clear();
        Span<World3DInstanceSpatialGpu> poses = context.AllocateTransient<World3DInstanceSpatialGpu>(_motionChanges.Count, out BufferSlice poseBuffer);
        int poseCount = 0;
        foreach ((int slot, World3DInstanceSpatialGpu? change) in _motionChanges)
        {
            if (change is not World3DInstanceSpatialGpu pose)
            {
                slots[slot] = uint.MaxValue;
                continue;
            }
            poses[poseCount++] = pose;
            slots[slot] = (uint)poseCount;
        }
        _frameMotion = new(previousViewPlusOne, slotBuffer, poseBuffer);
        return true;
    }

    private readonly record struct GBufferMotionHistory(uint PreviousViewPlusOne, BufferSlice Slots, BufferSlice Poses);
}
