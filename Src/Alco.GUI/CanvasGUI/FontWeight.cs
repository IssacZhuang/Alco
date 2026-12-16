namespace Alco.GUI;

/// <summary>
/// Controls the SDF stroke weight used when rendering UI text.
/// </summary>
public enum FontWeight : byte
{
    /// <summary>Standard font stroke weight.</summary>
    Regular = 0,

    /// <summary>Slightly thickened stroke weight for emphasized labels and tabs.</summary>
    SemiBold = 1,

    /// <summary>Heavy stroke weight for titles, hero numbers, and inverted focus states.</summary>
    Bold = 2,
}
