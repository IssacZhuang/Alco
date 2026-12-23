using System.Numerics;

namespace Alco
{
    /// <summary>
    /// Describes a 3D ray cast contact point, normal, and hit fraction.
    /// </summary>
    public struct RaycastHit3D
    {
        /// <summary>World-space hit position.</summary>
        public Vector3 Point;
        /// <summary>Outward unit normal.</summary>
        public Vector3 Normal;
        /// <summary>Parameter along the displacement.</summary>
        public float Fraction;
        /// <summary>Whether the ray began strictly inside the target.</summary>
        public bool StartedInside;

        /// <summary>Formats the hit for diagnostics.</summary>
        public override readonly string ToString()
        {
            return $"point: {Point}, normal: {Normal}";
        }
    }
}

