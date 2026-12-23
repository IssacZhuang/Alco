namespace Alco;

/// <summary>Describes a change in the observed set of geometric contacts.</summary>
public enum ContactEventPhase : byte
{
    /// <summary>First observation of a contact.</summary>
    Enter,
    /// <summary>Contact observed in consecutive steps.</summary>
    Stay,
    /// <summary>Contact absent after a previous observation.</summary>
    Exit
}
