using Content.Shared.Atmos.Components;
using Content.Shared.Tag;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;

namespace Content.Shared.Atmos;

public sealed class BreachWindCollisionSystem : EntitySystem
{
    [Dependency] private readonly SharedBroadphaseSystem _broadphase = default!;
    [Dependency] private readonly TagSystem _tags = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<BreachWindComponent, PreventCollideEvent>(OnPreventCollide);
        SubscribeLocalEvent<BreachWindComponent, ComponentStartup>((uid, _, _) => RefreshContacts(uid));
        SubscribeLocalEvent<BreachWindComponent, ComponentShutdown>((uid, _, _) => RefreshContacts(uid));
    }

    private void OnPreventCollide(Entity<BreachWindComponent> ent, ref PreventCollideEvent args)
    {
        // TableLayer also covers machines and other obstacles. Only bypass actual tables.
        if (args.OurFixture.Hard && args.OtherFixture.Hard && _tags.HasTag(args.OtherEntity, "Table"))
            args.Cancelled = true;
    }

    private void RefreshContacts(EntityUid uid)
    {
        // The body can already be pressed against a table when the window breaks.
        if (TerminatingOrDeleted(uid) || !TryComp<FixturesComponent>(uid, out var fixtures))
            return;

        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (fixture.Hard)
                _broadphase.Refilter(uid, fixture);
        }
    }
}
