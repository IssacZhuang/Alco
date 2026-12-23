using System.Numerics;
using System.Runtime.CompilerServices;
using Alco.Rendering;

namespace Alco.GUI.Test;

/// <summary>
/// Regression tests for <see cref="Canvas"/> node lifetime, disposal and finalization safety.
/// </summary>
[TestFixture]
public class CanvasDisposeTests
{
    /// <summary>Clicking a control that rebuilds its parent must release the detached subtree.</summary>
    [Test]
    public void RemoveAllChildren_DuringClick_ClearsNestedSelectionAndHover()
    {
        using var host = new UITestHost();
        var input = new TestInputTracker { CursorPosition = new Vector2(64f), IsMouseLeftPressing = true };
        using var canvas = new Canvas(host.RenderingSystem, input, Font.Create(UITestHost.LoadDefaultFontBytes()), input.WindowSize);
        var panel = new UINode { Size = input.WindowSize };
        var button = new UISelectable { Size = new Vector2(32f) };
        panel.Add(button);
        canvas.Root.Add(panel);
        button.EventOnClick += (_, _) => canvas.Root.RemoveAllChildren();

        canvas.Tick(0.016f);
        canvas.PrepareRender();
        Assert.That(canvas.Selected, Is.SameAs(button));
        input.IsMouseLeftPressing = false;
        canvas.PrepareRender();

        Assert.Multiple(() =>
        {
            Assert.That(panel.Parent, Is.Null);
            Assert.That(button.Parent, Is.SameAs(panel));
            Assert.That(canvas.Selected, Is.Null);
            Assert.That(canvas.Hovered, Is.Null);
            Assert.That(canvas.Holded, Is.Null);
        });
    }

    /// <summary>
    /// Verifies that finalizing an uninitialized <see cref="Canvas"/> instance does not throw.
    /// </summary>
    [Test]
    public void Finalize_UninitializedCanvas_DoesNotThrow()
    {
        WeakReference<Canvas> weakRef = CreateUninitializedCanvas();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(weakRef.TryGetTarget(out _), Is.False);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Canvas> CreateUninitializedCanvas()
    {
        Canvas canvas = (Canvas)RuntimeHelpers.GetUninitializedObject(typeof(Canvas));
        return new WeakReference<Canvas>(canvas);
    }
}
