#language slang 2025
module AlcoRendering_MotionVectors;

// Both clip positions must be unjittered and interpolated before the perspective divide.
public float2 alco_motion_vector(float4 currentClip, float4 previousClip)
{
    if (!(currentClip.w > 0.0 && previousClip.w > 0.0))
        return float2(0.0);

    float2 delta = (previousClip.xy / previousClip.w - currentClip.xy / currentClip.w) * float2(0.5, -0.5);
    return all(isfinite(delta)) && all(abs(delta) <= 65504.0) ? delta : float2(0.0);
}
