using System.Numerics;
using System.Runtime.InteropServices;
using Alco;
using Alco.Graphics;

namespace _11_LLM;

/// <summary>
/// A simple cube entity for rendering.
/// </summary>
public class Cube
{
    /// <summary>
    /// Root payload passed to the cube shader for a single draw.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CubeRoot
    {
        /// <summary>Row-major camera view-projection matrix.</summary>
        public Matrix4x4 ViewProjection;
        /// <summary>Row-major world transform matrix.</summary>
        public Matrix4x4 Model;
        /// <summary>Linear RGBA tint color.</summary>
        public Vector4 Color;
    }

    /// <summary>
    /// The transform of the cube.
    /// </summary>
    public Transform3D Transform;

    /// <summary>
    /// Gets the collision shape of the cube.
    /// </summary>
    public ShapeBox3D Shape => new ShapeBox3D(Transform.Position, Transform.Scale, Transform.Rotation);

    /// <summary>
    /// Gets or sets the color of the cube.
    /// </summary>
    public ColorFloat Color { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Cube"/> class.
    /// </summary>
    /// <param name="color">The initial tint color of the cube.</param>
    public Cube(ColorFloat color)
    {
        Color = color;
        Transform = Transform3D.Identity;
    }

    /// <summary>
    /// Draws the cube into the active render pass using the bindless root payload.
    /// </summary>
    /// <param name="render">The active render scope.</param>
    /// <param name="material">The cube material.</param>
    /// <param name="viewProjection">The row-major camera view-projection matrix.</param>
    public void OnDraw(in RenderContext.RenderScope render, Material material, in Matrix4x4 viewProjection)
    {
        CubeRoot root = new()
        {
            ViewProjection = viewProjection,
            Model = Transform.Matrix,
            Color = new Vector4(Color.R, Color.G, Color.B, Color.A),
        };
        render.Draw(material, in root, DepthStencilState.Write, vertexCount: 36u);
    }
}

