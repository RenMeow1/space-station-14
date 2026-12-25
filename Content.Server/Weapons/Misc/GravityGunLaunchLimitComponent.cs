namespace Content.Server.Weapons.Misc;

/// <summary>
/// Limits gravity gun launches for small, highly elastic props that can cross
/// a wall seam between collision checks.
/// </summary>
[RegisterComponent]
public sealed partial class GravityGunLaunchLimitComponent : Component
{
    [DataField(required: true)]
    public float MaxSpeed;
}
