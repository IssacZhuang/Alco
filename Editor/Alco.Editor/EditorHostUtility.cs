using System.Runtime.InteropServices;
using Alco.Engine;
using Alco.Graphics;
using Alco.ImGUI;
using Alco.IO;
using Alco.Rendering;

namespace Alco.Editor;

/// <summary>
/// Shared helper routines for editor engine hosts (<see cref="EditorEngine"/> and game-specific hosts)
/// covering built-in ImGui font registration and main-presenter frame clearing.
/// </summary>
public static class EditorHostUtility
{
    /// <summary>
    /// Loads the default built-in font for Basic, Chinese, Japanese, Korean, and Cyrillic glyph ranges
    /// into the active <see cref="ImGUIRenderer"/>.
    /// </summary>
    /// <param name="assetSystem">Asset system providing built-in font assets.</param>
    public static void LoadDefaultImGuiFonts(AssetSystem assetSystem)
    {
        ArgumentNullException.ThrowIfNull(assetSystem);
        if (ImGUIRenderer.Instance == null)
        {
            return;
        }

        if (assetSystem.TryLoadRaw(BuiltInAssetsPath.Font_Default, out SafeMemoryHandle data))
        {
            ReadOnlySpan<byte> span = data.AsSpan();
            ImGUIRenderer.Instance.AddFontForLanguage(span, FontLanguage.Basic);
            ImGUIRenderer.Instance.AddFontForLanguage(span, FontLanguage.Chinese);
            ImGUIRenderer.Instance.AddFontForLanguage(span, FontLanguage.Japanese);
            ImGUIRenderer.Instance.AddFontForLanguage(span, FontLanguage.Korean);
            ImGUIRenderer.Instance.AddFontForLanguage(span, FontLanguage.Cyrillic);
        }
    }

    /// <summary>
    /// Clears the current main presenter swapchain target to opaque black and enqueues the context
    /// so subsequent ImGui overlay rendering draws cleanly on top. No-op when headless or invalid.
    /// </summary>
    /// <param name="renderContext">Per-frame command context owned by the host.</param>
    /// <param name="presenter">Engine main presenter.</param>
    public static void ClearMainPresenterFrame(RenderContext? renderContext, ViewPresenter presenter)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        if (renderContext == null || !presenter.HasValidFrame)
        {
            return;
        }

        RenderTarget target = presenter.CurrentRenderTarget;
        if (!target.IsValid)
        {
            return;
        }

        bool begun = false;
        try
        {
            renderContext.BeginFrame();
            begun = true;

            ColorAttachment colorAttachment = new()
            {
                Target = target,
                Load = LoadOp.Clear,
                Store = StoreOp.Store,
                Clear = new System.Numerics.Vector4(0f, 0f, 0f, 1f),
            };
            RenderingDesc pass = new()
            {
                Colors = MemoryMarshal.CreateReadOnlySpan(ref colorAttachment, 1),
            };
            using (renderContext.BeginRenderPass(pass))
            {
            }

            presenter.EnqueueFrameContext(renderContext);
        }
        catch
        {
            if (begun)
            {
                renderContext.DiscardFrame();
            }
            throw;
        }
    }
}
