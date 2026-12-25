using System.Numerics;
using Robust.Shared.Audio;
using Robust.Shared.Map;
using Robust.Shared.Serialization;

namespace Content.Shared.Weapons.Misc;

/// <summary>
/// The client only needs the prototype and the existing tether appearance flag.
/// The server owns the item list and the current target.
/// </summary>
[RegisterComponent]
public sealed partial class GravityBallGunComponent : Component
{
    public const float Range = 8f;

    [DataField]
    public SoundSpecifier HoldSound = new SoundPathSpecifier("/Audio/Weapons/weoweo.ogg")
    {
        Params = AudioParams.Default.WithLoop(true).WithVolume(-8f),
    };

    [DataField]
    public SoundSpecifier LaunchSound = new SoundPathSpecifier("/Audio/Weapons/soup.ogg")
    {
        Params = AudioParams.Default.WithVolume(2f),
    };

    public TimeSpan NextFire;
    public EntityUid? Stream;
    public EntityUid? Holder;
    public EntityCoordinates Target;
    public readonly List<(EntityUid Item, Vector2 Slot)> Items = new();
}

[Serializable, NetSerializable]
public enum GravityBallAction : byte
{
    Aim,
    GrabOrDrop,
    Fire,
}

[Serializable, NetSerializable]
public sealed class GravityBallAimEvent(NetEntity gun, NetCoordinates target, GravityBallAction action = GravityBallAction.Aim) : EntityEventArgs
{
    public readonly GravityBallAction Action = action;
    public readonly NetEntity Gun = gun;
    public readonly NetCoordinates Target = target;
}
