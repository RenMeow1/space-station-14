using System.Numerics;
using Content.Server.Construction.Components;
using Content.Shared.Atmos.Components;
using Content.Shared.Climbing.Components;
using Content.Shared.Stunnable;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    [Dependency] private readonly SharedStunSystem _windStun = default!;

    private void InitializeWindImpacts()
    {
        SubscribeLocalEvent<BreachWindComponent, StartCollideEvent>(OnWindImpact);
    }

    private const float WindKnockdownSpeed = 2.25f;
    private readonly HashSet<EntityUid> _windImpacts = new();
    private readonly HashSet<EntityUid> _windTables = new();

    private void OnWindImpact(Entity<BreachWindComponent> ent, ref StartCollideEvent args)
    {
        if (!args.OurFixture.Hard || !args.OtherFixture.Hard || !_windMobs.HasComp(ent.Owner) ||
            !(HasComp<ClimbableComponent>(args.OtherEntity) || HasComp<ComputerComponent>(args.OtherEntity)))
            return;

        // Contact normals can point either way. Ignore tangential speed.
        var relative = args.OurBody.LinearVelocity - args.OtherBody.LinearVelocity;
        if (MathF.Abs(Vector2.Dot(relative, args.WorldNormal)) >= WindKnockdownSpeed)
            _windImpacts.Add(ent.Owner);
    }

    // Table collisions are filtered so the wind can carry bodies across them.
    // Check actual shape overlap for fast mobs only, excluding loose item piles.
    private void CheckWindTableImpact(EntityUid uid, EntityUid grid, PhysicsComponent body, TransformComponent xform)
    {
        var velocity = body.LinearVelocity;
        if (velocity.LengthSquared() < WindKnockdownSpeed * WindKnockdownSpeed ||
            !HasComp<BreachWindComponent>(uid) || HasComp<KnockedDownComponent>(uid) ||
            !TryComp<FixturesComponent>(uid, out var fixtures))
            return;

        _windTables.Clear();
        var transform = _physics.GetRelativePhysicsTransform((uid, xform), grid);
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (fixture.Hard)
                _lookup.GetLocalEntitiesIntersecting(grid, fixture.Shape, transform, _windTables, LookupFlags.Static);
        }

        foreach (var other in _windTables)
        {
            if (!_windTags.HasTag(other, "Table"))
                continue;

            var delta = XformSystem.GetWorldPosition(other) - XformSystem.GetWorldPosition(uid);
            if (Vector2.Dot(velocity, delta) > WindKnockdownSpeed * delta.Length())
            {
                _windImpacts.Add(uid);
                break;
            }
        }
    }

    private void ResolveWindImpacts()
    {
        // Outside the physics callback, at most once per mob. Never refresh
        // an existing knockdown from continued contact with furniture.
        foreach (var uid in _windImpacts)
        {
            if (!TerminatingOrDeleted(uid) && !HasComp<KnockedDownComponent>(uid) && !_windBuckle.IsBuckled(uid))
                _windStun.TryKnockdown(uid, TimeSpan.FromSeconds(1.5), drop: false);
        }
        _windImpacts.Clear();
    }
}
