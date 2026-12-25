using System.Numerics;
using Content.Shared.ActionBlocker;
using Content.Shared.Camera;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Throwing;
using Robust.Shared.Timing;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Mobs.Components;
using Content.Shared.Weapons.Misc;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.Server.Weapons.Misc;

/// <summary>
/// Admin test tool. Assign each loose item a stable point in a disk once per pickup.
/// No joints, item-to-item comparisons, teleportation or collision changes.
/// </summary>
public sealed class GravityBallGunSystem : EntitySystem
{
    [Dependency] private readonly ActionBlockerSystem _blocker = default!;
    [Dependency] private readonly SharedCameraRecoilSystem _recoil = default!;
    [Dependency] private readonly ThrowingSystem _throwing = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly EntityLookupSystem _lookup = default!;
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly SharedPhysicsSystem _physics = default!;
    [Dependency] private readonly SharedContainerSystem _containers = default!;
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<GravityBallAimEvent>(OnAim);
        SubscribeLocalEvent<GravityBallGunComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<GravityBallGunComponent, ActivateInWorldEvent>(OnActivate);
    }

    private void OnAim(GravityBallAimEvent msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not {} user ||
            !_hands.TryGetActiveItem(user, out var active) || GetNetEntity(active.Value) != msg.Gun ||
            !TryComp<GravityBallGunComponent>(active, out var gun) ||
            gun.Holder != null && gun.Holder != user)
            return;

        var target = GetCoordinates(msg.Target);
        if (!target.IsValid(EntityManager) ||
            !(HasComp<MapGridComponent>(target.EntityId) || HasComp<MapComponent>(target.EntityId)) ||
            Transform(target.EntityId).MapID != Transform(user).MapID)
            return;

        if (msg.Action == GravityBallAction.Aim)
        {
            if (gun.Holder == user)
                gun.Target = target;
            return;
        }

        if (!_blocker.CanInteract(user, active) || !_blocker.CanUseHeldEntity(user, active.Value) ||
            _containers.IsEntityInContainer(user))
            return;

        var origin = _transform.GetMapCoordinates(user);
        var click = _transform.ToMapCoordinates(target);
        var offset = click.Position - origin.Position;
        var lengthSquared = offset.LengthSquared();
        if (!float.IsFinite(lengthSquared))
            return;

        var inRange = lengthSquared <= GravityBallGunComponent.Range * GravityBallGunComponent.Range;
        if (msg.Action == GravityBallAction.GrabOrDrop)
        {
            if (gun.Holder != null)
                Release((active.Value, gun));
            else if (inRange)
                Gather((active.Value, gun), user, target, click);
            return;
        }

        if (msg.Action != GravityBallAction.Fire || lengthSquared < 0.01f ||
            gun.NextFire > _timing.CurTime || gun.Holder == null && !inRange)
            return;

        gun.NextFire = _timing.CurTime + TimeSpan.FromSeconds(0.35);
        Fire((active.Value, gun), user, origin, click, Vector2.Normalize(offset));
    }

    private void OnShutdown(Entity<GravityBallGunComponent> gun, ref ComponentShutdown args)
    {
        _audio.Stop(gun.Comp.Stream);
    }

    private void OnActivate(Entity<GravityBallGunComponent> gun, ref ActivateInWorldEvent args)
    {
        if (args.Handled || gun.Comp.Holder != args.User)
            return;

        Release(gun);
        args.Handled = true;
    }

    private const LookupFlags LooseItems = LookupFlags.Dynamic | LookupFlags.Sensors | LookupFlags.Sundries;

    private void Fire(Entity<GravityBallGunComponent> gun, EntityUid user, MapCoordinates origin,
        MapCoordinates click, Vector2 forward)
    {
        if (gun.Comp.Holder == null)
        {
            // A quick punt should only throw the closest loose object, even in a pile.
            EntityUid? nearest = null;
            var best = 0.85f * 0.85f;
            foreach (var (uid, _) in _lookup.GetEntitiesInRange<ItemComponent>(click, 0.85f, LooseItems))
            {
                if (uid == user || uid == gun.Owner || !Eligible(uid, out _))
                    continue;

                var distance = Vector2.DistanceSquared(_transform.GetWorldPosition(uid), click.Position);
                if (distance >= best)
                    continue;

                best = distance;
                nearest = uid;
            }

            if (nearest is not {} item)
                return;

            Launch(user, item, forward * 27f, true);
        }
        else
        {
            // A single throw gets normal throw impacts. Large volleys use one velocity
            // write per body, without adding thousands of temporary throw components.
            var single = gun.Comp.Items.Count == 1;
            foreach (var (item, slot) in gun.Comp.Items)
            {
                if (HasComp<ItemComponent>(item) && Transform(item).MapID == origin.MapId)
                    Launch(user, item, forward * 34f + slot * 3f, single);
            }
            Release(gun);
        }

        Spawn("EffectGravityPulse", new MapCoordinates(origin.Position + forward * 0.65f, origin.MapId));
        _recoil.KickCamera(user, -forward * 0.35f);
        _audio.PlayPvs(gun.Comp.LaunchSound, gun.Owner);
    }

    private void Launch(EntityUid user, EntityUid item, Vector2 velocity, bool single)
    {
        if (!Eligible(item, out var body))
            return;

        if (TryComp<GravityGunLaunchLimitComponent>(item, out var limit) &&
            velocity.LengthSquared() > limit.MaxSpeed * limit.MaxSpeed)
            velocity = Vector2.Normalize(velocity) * limit.MaxSpeed;

        if (single)
        {
            // TryThrow adds impulse to existing momentum, so cancel any pull first.
            _physics.SetLinearVelocity(item, Vector2.Zero, body: body);
            _throwing.TryThrow(item, Vector2.Normalize(velocity) * 12f, body!, Transform(item),
                velocity.Length(), user, pushbackRatio: 0f, recoil: false, playSound: false);
            return;
        }

        _physics.SetLinearVelocity(item, velocity, body: body);
    }

    private void Gather(Entity<GravityBallGunComponent> gun, EntityUid user, EntityCoordinates target, MapCoordinates click)
    {
        var items = gun.Comp.Items;
        foreach (var (uid, _) in _lookup.GetEntitiesInRange<ItemComponent>(click, 2.5f, LooseItems))
        {
            if (uid == gun.Owner || uid == user || !Eligible(uid, out _))
                continue;

            items.Add((uid, default));
            if (items.Count == 5000)
                break;
        }

        if (items.Count == 0)
            return;

        // Golden angle spiral with equal area per slot.
        for (var i = 0; i < items.Count; i++)
        {
            var (sin, cos) = MathF.SinCos(i * 2.399963f);
            items[i] = (items[i].Item, new Vector2(cos, sin) * (0.85f * MathF.Sqrt(i / (float)items.Count)));
        }
        gun.Comp.Holder = user;
        gun.Comp.Target = target;
        gun.Comp.Stream = _audio.PlayPvs(gun.Comp.HoldSound, gun.Owner)?.Entity;
        _appearance.SetData(gun.Owner, SharedTetherGunSystem.TetherVisualsStatus.Key, true);
    }

    private bool Eligible(EntityUid uid, out PhysicsComponent? body)
    {
        return TryComp(uid, out body) && body.BodyType == BodyType.Dynamic &&
               (body.CanCollide || (!body.Awake && HasComp<CollisionWakeComponent>(uid))) &&
               !Transform(uid).Anchored && !HasComp<MobStateComponent>(uid) && !_containers.IsEntityInContainer(uid);
    }

    private void Release(Entity<GravityBallGunComponent> gun)
    {
        _audio.Stop(gun.Comp.Stream);
        gun.Comp.Stream = null;
        gun.Comp.Items.Clear();
        gun.Comp.Holder = null;
        _appearance.SetData(gun.Owner, SharedTetherGunSystem.TetherVisualsStatus.Key, false);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var guns = EntityQueryEnumerator<GravityBallGunComponent>();
        while (guns.MoveNext(out var uid, out var gun))
        {
            if (gun.Holder is not {} holder)
                continue;
            if (!_hands.TryGetActiveItem(holder, out var active) || active != uid || !gun.Target.IsValid(EntityManager))
            {
                Release((uid, gun));
                continue;
            }

            var user = _transform.GetMapCoordinates(holder);
            var target = _transform.ToMapCoordinates(gun.Target);
            var deltaAim = target.Position - user.Position;
            if (target.MapId != user.MapId || !float.IsFinite(deltaAim.LengthSquared()))
            {
                Release((uid, gun));
                continue;
            }

            const float range = GravityBallGunComponent.Range;
            var center = deltaAim.LengthSquared() > range * range
                ? user.Position + Vector2.Normalize(deltaAim) * range
                : target.Position;
            var items = gun.Items;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var (item, slot) = items[i];
                if (HasComp<ItemComponent>(item) && Eligible(item, out var body))
                {
                    var position = _transform.GetMapCoordinates(item);
                    var delta = center + slot - position.Position;
                    if (position.MapId == user.MapId && Vector2.DistanceSquared(position.Position, user.Position) <= 144)
                    {
                        var distance = delta.Length();
                        if (distance > 0.025f || body!.LinearVelocity.LengthSquared() > 0.01f)
                        {
                            var velocity = distance <= 0.025f ? Vector2.Zero : delta * MathF.Min(12f, 16f / distance);
                            _physics.SetLinearVelocity(item, velocity, body: body);
                        }
                        continue;
                    }
                }

                items[i] = items[^1];
                items.RemoveAt(items.Count - 1);
            }
            if (items.Count == 0)
                Release((uid, gun));
        }
    }
}
