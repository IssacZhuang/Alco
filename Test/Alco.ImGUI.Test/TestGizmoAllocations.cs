using System.Numerics;
using static Alco.ImGUI.Test.GizmoTestSupport;

namespace Alco.ImGUI.Test;

/// <summary>
/// Regression tests that per-frame gizmo core frames allocate no managed memory.
/// </summary>
[TestFixture]
public class TestGizmoAllocations
{
    /// <summary>Tests that core translate drag frames allocate no managed memory.</summary>
    [Test]
    public void TranslateDrag_CoreFrames_AllocateNothing()
    {
        (Matrix4x4 view, Matrix4x4 projection) = CreatePerspectiveCamera(new Vector3(0f, 0f, -10f), Vector3.Zero, Vector3.UnitY);
        GizmoContext ctx = CreateContext();
        Matrix4x4 model = Matrix4x4.Identity;
        const GizmoOperation op = GizmoOperation.Translate;

        Frame(ctx, new Vector2(5f, 5f), false, view, projection, op, GizmoMode.World, ref model);
        float sf = ctx.ScreenFactor;
        Vector2 grab = ToScreen(new Vector3(0.55f * sf, 0f, 0f), view, projection);

        // Warm-up: activate and drag once so any one-time allocations happen before measuring.
        Frame(ctx, grab, false, view, projection, op, GizmoMode.World, ref model);
        Frame(ctx, grab, true, view, projection, op, GizmoMode.World, ref model);
        Frame(ctx, grab + new Vector2(40f, 0f), true, view, projection, op, GizmoMode.World, ref model);

        long allocated = MeasureTranslateDrag(ctx, grab, view, projection, ref model);

        Assert.That(allocated, Is.EqualTo(0), "per-frame core path must not allocate");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static long MeasureTranslateDrag(GizmoContext ctx, Vector2 grab, in Matrix4x4 view, in Matrix4x4 projection, ref Matrix4x4 model)
    {
        const GizmoOperation op = GizmoOperation.Translate;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            Frame(ctx, grab + new Vector2(40f + i, 0f), true, view, projection, op, GizmoMode.World, ref model);
        }
        return GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }

    /// <summary>Tests that core rotate drag frames allocate no managed memory.</summary>
    [Test]
    public void RotateDrag_CoreFrames_AllocateNothing()
    {
        (Matrix4x4 view, Matrix4x4 projection) = CreatePerspectiveCamera(new Vector3(0f, 0f, -10f), Vector3.Zero, Vector3.UnitY);
        GizmoContext ctx = CreateContext();
        Matrix4x4 model = Matrix4x4.Identity;
        const GizmoOperation op = GizmoOperation.Rotate;

        // Find a point on the Z rotation ring (screen-projected circle around the origin).
        Frame(ctx, new Vector2(5f, 5f), false, view, projection, op, GizmoMode.World, ref model);
        float sf = ctx.ScreenFactor;
        Vector2 grab = ToScreen(new Vector3(0f, 0f, 0f), view, projection);
        // Ring radius in world units ~ ScreenFactor * 1.2; grab along +Y of the ring in world space.
        grab = ToScreen(new Vector3(0f, 1.2f * sf, 0f), view, projection);

        Frame(ctx, grab, false, view, projection, op, GizmoMode.World, ref model);
        Frame(ctx, grab, true, view, projection, op, GizmoMode.World, ref model);
        Frame(ctx, grab + new Vector2(20f, 10f), true, view, projection, op, GizmoMode.World, ref model);

        long allocated = MeasureRotateDrag(ctx, grab, view, projection, ref model);

        Assert.That(allocated, Is.EqualTo(0), "per-frame core path must not allocate");
    }

    /// <summary>Tests that core bounds drag frames allocate no managed memory.</summary>
    [Test]
    public void BoundsDrag_CoreFrames_AllocateNothing()
    {
        (Matrix4x4 view, Matrix4x4 projection) = CreatePerspectiveCamera(new Vector3(-10f, 0.5f, 0.5f), new Vector3(0f, 0.5f, 0.5f), Vector3.UnitY);
        GizmoContext ctx = CreateContext();
        BoundingBox3D bounds = new BoundingBox3D(Vector3.Zero, Vector3.One);

        Frame(ctx, new Vector2(5f, 5f), false, view, projection, ref bounds);
        Vector2 grab = ToScreen(Vector3.Zero, view, projection);
        Frame(ctx, grab, true, view, projection, ref bounds);
        Frame(ctx, grab + new Vector2(20f, 10f), true, view, projection, ref bounds);

        long allocated = MeasureBoundsDrag(ctx, grab, view, projection, ref bounds);

        Assert.That(allocated, Is.EqualTo(0), "per-frame core path must not allocate");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static long MeasureBoundsDrag(GizmoContext ctx, Vector2 grab, in Matrix4x4 view, in Matrix4x4 projection, ref BoundingBox3D bounds)
    {
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            Frame(ctx, grab + new Vector2(20f + i, 10f), true, view, projection, ref bounds);
        }
        return GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static long MeasureRotateDrag(GizmoContext ctx, Vector2 grab, in Matrix4x4 view, in Matrix4x4 projection, ref Matrix4x4 model)
    {
        const GizmoOperation op = GizmoOperation.Rotate;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 16; i++)
        {
            Frame(ctx, grab + new Vector2(20f + i, 10f), true, view, projection, op, GizmoMode.World, ref model);
        }
        return GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
    }
}
