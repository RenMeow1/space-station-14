using System.Linq;
using Content.Server.Atmos.Components;
using Content.Server.Destructible;
using Content.Shared.Construction;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Tag;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    [Dependency] private readonly TagSystem _windTags = default!;
    [Dependency] private readonly DestructibleSystem _windDestructible = default!;

    // Only track grilles uncovered by a window during the current breach.
    private readonly Dictionary<EntityUid, TimeSpan> _exposedGrilles = new();
    private readonly HashSet<EntityUid> _windDriven = new();
    private readonly HashSet<EntityUid> _grilleHits = new();
    private readonly HashSet<EntityUid> _grilleContacts = new();

    private void InitializeBreachGrilles()
    {
        SubscribeLocalEvent<AirtightComponent, EntityTerminatingEvent>(OnWindowRemoved);
        SubscribeLocalEvent<SharedCanBuildWindowOnTopComponent, StartCollideEvent>(OnGrilleImpact);
    }

    private void OnWindowRemoved(Entity<AirtightComponent> window, ref EntityTerminatingEvent args)
    {
        if (!_itemDecompression || !_windTags.HasTag(window.Owner, "Window"))
            return;

        var xform = Transform(window.Owner);
        if (!xform.Anchored || xform.GridUid is not {} grid || TerminatingOrDeleted(grid) ||
            !TryComp<MapGridComponent>(grid, out var mapGrid))
            return;

        var tile = XformSystem.GetGridOrMapTilePosition(window.Owner, xform);
        foreach (var uid in _mapSystem.GetAnchoredEntities(grid, mapGrid, tile))
        {
            if (HasComp<SharedCanBuildWindowOnTopComponent>(uid))
                _exposedGrilles[uid] = _gameTiming.CurTime + TimeSpan.FromSeconds(10);
        }
    }

    private void OnGrilleImpact(Entity<SharedCanBuildWindowOnTopComponent> grille, ref StartCollideEvent args)
    {
        // A bouncing object can leave contact before the next server tick.
        if (_exposedGrilles.ContainsKey(grille.Owner) && args.OurFixture.Hard && args.OtherFixture.Hard &&
            _windDriven.Contains(args.OtherEntity))
            _grilleHits.Add(grille.Owner);
    }

    private void UpdateBreachGrilles()
    {
        // Resolve outside the physics callback, once per grille even for a large pile.
        foreach (var (uid, expires) in _exposedGrilles)
        {
            if (!_itemDecompression || expires < _gameTiming.CurTime || TerminatingOrDeleted(uid) ||
                !TryComp<PhysicsComponent>(uid, out var body) || !Transform(uid).Anchored)
            {
                _exposedGrilles.Remove(uid);
                continue;
            }

            // Include items that were already pressed against the grille when the glass broke.
            if (!_grilleHits.Contains(uid))
            {
                if (body.ContactCount == 0 || _windDriven.Count == 0)
                    continue;

                _grilleContacts.Clear();
                _physics.GetContactingEntities((uid, body), _grilleContacts);
                if (!_grilleContacts.Overlaps(_windDriven))
                    continue;
            }

            _exposedGrilles.Remove(uid);
            var xform = Transform(uid);
            if (xform.GridUid is not {} grid || !TryComp<MapGridComponent>(grid, out var mapGrid))
                continue;

            var tile = XformSystem.GetGridOrMapTilePosition(uid, xform);
            if (_mapSystem.GetAnchoredEntities(grid, mapGrid, tile).Any(ent => _windTags.HasTag(ent, "Window")))
                continue;

            // Use the normal damage threshold so construction creates a repairable broken grille.
            var threshold = _windDestructible.DestroyedAt(uid);
            if (threshold == FixedPoint2.MaxValue || !TryComp<DamageableComponent>(uid, out var damageable) ||
                damageable.TotalDamage >= threshold)
                continue;

            var damage = new DamageSpecifier { DamageDict = { ["Blunt"] = threshold - damageable.TotalDamage } };
            _damage.ChangeDamage((uid, damageable), damage, ignoreResistances: true);
        }
        _grilleHits.Clear();
        _windDriven.Clear();
    }
}
