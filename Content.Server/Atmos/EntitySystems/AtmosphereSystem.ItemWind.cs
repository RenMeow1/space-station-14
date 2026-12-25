using System.Numerics;
using Content.Shared.Atmos;
using Content.Shared.Atmos.Components;
using Content.Shared.Buckle;
using Content.Shared.Clothing;
using Content.Shared.Damage.Components;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Physics;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;

namespace Content.Server.Atmos.EntitySystems;

public sealed partial class AtmosphereSystem
{
    [Dependency] private readonly SharedBuckleSystem _windBuckle = default!;
    [Dependency] private readonly InventorySystem _windInventory = default!;
    [Dependency] private readonly ItemToggleSystem _windToggle = default!;

    private readonly record struct WindFlow(Vector2 Target, Vector2 Spread, float Strength, float PressureScale, Vector2 Breach, Vector2 Axis)
    {
        public bool Outlet => Axis != Vector2.Zero;
    }

    private readonly record struct PendingSpray(PhysicsComponent Body, TransformComponent Transform,
        Vector2 Edge, Vector2 Axis, float Lane, TimeSpan Expires);

    // One flow sample per tile, reused until the next HighPressureDelta pass. Only items
    // found during that pass need steering. Never query neighbors per item or per tick.
    private sealed class ItemWind
    {
        public readonly Dictionary<Vector2i, WindFlow> Tiles = new();
        // Cache the components already resolved during the pressure pass. References
        // expire with this flow sample, or earlier when a component stops running.
        public readonly List<(EntityUid Id, PhysicsComponent Body, TransformComponent Transform,
            MovedByPressureComponent Pressure, MetaDataComponent Meta)> Items = new();
        public readonly List<EntityUid> Mobs = new();
        // Crossings can straddle two atmosphere samples.
        public readonly Dictionary<EntityUid, PendingSpray> Spray = new();
        public int WakePhase;
    }

    private readonly Dictionary<EntityUid, ItemWind> _itemWinds = new();

    private ItemWind RecordItemFlow(TileAtmosphere tile, Vector2i outlet)
    {
        if (!_itemWinds.TryGetValue(tile.GridIndex, out var wind))
            _itemWinds.Add(tile.GridIndex, wind = new ItemWind());

        var step = tile.PressureDirection.CardinalToIntVec();
        var strength = MathF.Sqrt(tile.PressureDifference - _itemMinFlow);
        if (tile.AdjacentTiles[tile.PressureDirection.ToIndex()] is { Space: true })
        {
            // Carry momentum through the lip rather than aiming at the floor edge.
            var exit = (Vector2)tile.GridIndices + new Vector2(0.5f) + (Vector2)step * 1.5f;
            wind.Tiles[tile.GridIndices] = new WindFlow(exit, new Vector2(-step.Y, step.X) * 0.22f, strength, tile.MonstermosInfo.BreachPressureScale, exit, step);
            return wind;
        }

        var waypoint = FindWindWaypoint(tile);
        var delta = (Vector2)(waypoint - tile.GridIndices);
        var direction = Vector2.Normalize(delta);
        var distance = delta.Length();
        var target = (Vector2)waypoint + new Vector2(0.5f);
        // Leave room for a 0.32-tile radius ball at a one-tile opening. Keep the
        // wider fan upstream, then converge before reaching the frame.
        var width = Math.Clamp((distance - 1f) * 0.24f, 0.06f, 0.50f);
        var spread = new Vector2(-direction.Y, direction.X) * width;
        if (distance <= 2f && (delta.X == 0 || delta.Y == 0))
        {
            // Aim just beyond the leading edge to correct lateral error early.
            target = (Vector2)tile.GridIndices + new Vector2(0.5f) + (Vector2)step * 0.65f;
            spread = new Vector2(-step.Y, step.X) * 0.06f;
        }

        wind.Tiles[tile.GridIndices] = new WindFlow(target, spread, strength, tile.MonstermosInfo.BreachPressureScale, (Vector2)outlet + new Vector2(0.5f), Vector2.Zero);
        return wind;
    }

    // Follow the same outlet as the atmosphere flood fill. A tile can see a
    // distant waypoint even when the first cardinal step points sideways.
    // Use transfer directions because pressure directions are cleared as tiles run.
    private static Vector2i FindWindWaypoint(TileAtmosphere origin)
    {
        Span<Vector2i> path = stackalloc Vector2i[16];
        var current = origin;
        var direction = origin.PressureDirection;
        var count = 0;
        while (count < path.Length && direction != AtmosDirection.Invalid &&
               current.AdjacentTiles[direction.ToIndex()] is {} next && !next.Space &&
               next.MonstermosInfo.LastSlowQueueCycle == origin.MonstermosInfo.LastSlowQueueCycle)
        {
            path[count++] = next.GridIndices;
            current = next;
            direction = current.MonstermosInfo.CurrentTransferDirection;
        }

        for (var i = count - 1; i > 0; i--)
        {
            if (HasClearWindPath(origin, path[i]))
                return path[i];
        }

        return origin.GridIndices.Offset(origin.PressureDirection);
    }

    // Walk the dominant axis, requiring both connections around a diagonal
    // step. A wall or closed firelock must never become a diagonal shortcut.
    private static bool HasClearWindPath(TileAtmosphere tile, Vector2i target)
    {
        var delta = target - tile.GridIndices;
        var major = Math.Abs(delta.X);
        var minor = Math.Abs(delta.Y);
        var along = (delta.X > 0 ? AtmosDirection.East : AtmosDirection.West).ToIndex();
        var across = (delta.Y > 0 ? AtmosDirection.North : AtmosDirection.South).ToIndex();
        if (minor > major)
        {
            (major, minor) = (minor, major);
            (along, across) = (across, along);
        }

        var error = major / 2;
        for (var i = 0; i < major; i++)
        {
            if (tile.AdjacentTiles[along] is not { Space: false } next)
                return false;

            error += minor;
            if (error >= major)
            {
                if (next.AdjacentTiles[across] is not { Space: false } diagonal ||
                    tile.AdjacentTiles[across] is not { Space: false } side ||
                    side.AdjacentTiles[along] != diagonal)
                    return false;

                next = diagonal;
                error -= major;
            }
            tile = next;
        }
        return true;
    }

    private readonly HashSet<EntityUid> _carriedByWind = new();

    private void UpdateItemWind(float frameTime)
    {
        _carriedByWind.Clear();
        SteerWindBodies(frameTime);
        ResolveWindImpacts();
        var query = AllEntityQuery<BreachWindComponent>();
        while (query.MoveNext(out var uid, out var component))
        {
            if (!_carriedByWind.Contains(uid))
                RemCompDeferred(uid, component);
        }
    }

    private void SteerWindBodies(float frameTime)
    {
        UpdateBreachGrilles();
        if (_itemWinds.Count == 0)
            return;

        if (!_itemDecompression || !MonstermosEqualization || !MonstermosDepressurization ||
            !float.IsFinite(_itemMaxSpeed) || _itemMaxSpeed <= 0 || !float.IsFinite(_itemStrength) || _itemStrength <= 0)
        {
            _itemWinds.Clear();
            return;
        }

        var response = 1f - MathF.Exp(-30f * frameTime);
        foreach (var (grid, wind) in _itemWinds)
        {
            if (!_atmosQuery.TryGetComponent(grid, out var atmos) || !atmos.Simulated ||
                !TryComp<MapGridComponent>(grid, out var mapGrid) ||
                wind.Items.Count == 0 && wind.Mobs.Count == 0 && wind.Spray.Count == 0 && !atmos.ProcessingPaused)
            {
                _itemWinds.Remove(grid);
                continue;
            }

            if (Paused(grid))
                continue;

            var rotation = Matrix3x2.CreateRotation((float)XformSystem.GetWorldRotation(grid).Theta);
            // Spread the expensive first wake of a large pile across at most four ticks.
            // Already moving items always receive continuous steering.
            var phase = wind.Items.Count > 128 ? Math.Min(3, wind.WakePhase++) : 3;
            var tileScale = 1f / mapGrid.TileSize;
            if (wind.Spray.Count > 0)
                UpdateSpray(grid, wind, tileScale, rotation);

            foreach (var mob in wind.Mobs)
                SteerMob(mob, grid, tileScale, wind, rotation, response);

            for (var i = wind.Items.Count - 1; i >= 0; i--)
            {
                var (uid, body, xform, pressure, meta) = wind.Items[i];
                if (phase < (uid.Id & 3) && !body.Awake)
                    continue;

                if (!xform.Running || xform.ParentUid != grid || xform.Anchored ||
                    !body.Running || body.BodyType != BodyType.Dynamic || body.Mass <= 0 ||
                    !pressure.Running || !pressure.Enabled || !meta.Running || Paused(uid, meta) ||
                    !_windItems.HasComp(uid) || _windMobs.HasComp(uid) ||
                    _containers.IsEntityInContainer(uid, meta) || !SteerItem(uid, body, pressure, xform, xform.LocalPosition * tileScale,
                        wind, rotation, response))
                {
                    // An item that left the grid keeps its momentum. Remove it in constant time.
                    wind.Items[i] = wind.Items[^1];
                    wind.Items.RemoveAt(wind.Items.Count - 1);
                }
            }
        }
    }

    private void SteerMob(EntityUid uid, EntityUid grid, float tileScale, ItemWind wind,
        Matrix3x2 rotation, float response)
    {
        // Recheck restraints and boot power each tick, including for mobs without
        // MovedByPressure. They can buckle or switch their boots on mid-breach.
        if (!_windMobs.HasComp(uid) || !TryComp<TransformComponent>(uid, out var xform) ||
            xform.ParentUid != grid || xform.Anchored || Paused(uid) || _containers.IsEntityInContainer(uid) ||
            !TryComp<PhysicsComponent>(uid, out var body) || !body.CanCollide ||
            body.BodyType is not (BodyType.KinematicController or BodyType.Dynamic) ||
            _windBuckle.IsBuckled(uid) || HasComp<GodmodeComponent>(uid) ||
            _windInventory.TryGetSlotEntity(uid, "shoes", out var boots) &&
            HasComp<MagbootsComponent>(boots) && _windToggle.IsActivated(boots.Value))
            return;

        var position = xform.LocalPosition * tileScale;
        if (!wind.Tiles.TryGetValue(position.Floored(), out var flow))
            return;

        var resistance = 1f;
        if (TryComp<MovedByPressureComponent>(uid, out var pressure))
        {
            if (!pressure.Enabled)
                return;
            resistance = WindResistance(pressure);
        }

        CheckWindTableImpact(uid, grid, body, xform);

        // Character controllers do not respond like loose body masses. Aim at
        // the center of the gap without altering movement input or collision masks.
        var speed = MathF.Min(MathF.Min(_itemMaxSpeed, SpaceWindMaxVelocity), _itemStrength * flow.Strength / resistance);
        // The flood fill targets the first space tile. Keep full pull through
        // the opening, then halve it six tiles back, even for capped flows.
        var distance = MathF.Max(0f, Vector2.Distance(position, flow.Breach) - 1f);
        speed *= flow.PressureScale * 36f / (36f + distance * distance);
        if (float.IsFinite(speed) && speed > 0f)
            ApplyWind(uid, body, flow, position, rotation, response, speed, 0f);
    }

    private static float WindResistance(MovedByPressureComponent pressure)
        => MathF.Max(1f, pressure.MoveResist / 100f) * MathF.Max(1f, pressure.PressureResistance);

    private bool SteerItem(EntityUid uid, PhysicsComponent body, MovedByPressureComponent pressure, TransformComponent xform,
        Vector2 position, ItemWind wind, Matrix3x2 rotation, float response)
    {
        var tile = position.Floored();
        if (!wind.Tiles.TryGetValue(tile, out var flow))
            return false;

        // Stable variation even for consecutive IDs spawned at exactly the same point.
        // Offset across the flow stays inside a one-tile opening. Never jitter the target each tick.
        var seed = unchecked((uint)uid.Id * 2654435769u);
        var lane = (seed >> 16) * (2f / 65535f) - 1f;
        var variation = (seed & 65535) / 65535f;
        // Reserve the top of the speed range for the last tile. At 30 Hz with
        // floor damping 12, a single 14 m/s push can stop just short of the edge.
        var speedScale = flow.Outlet ? 1f : 0.46f + variation * 0.28f;
        var resistance = WindResistance(pressure);
        var speed = flow.PressureScale * speedScale * MathF.Min(_itemMaxSpeed, _itemStrength * flow.Strength / (resistance * body.Mass));
        if (!float.IsFinite(speed) || speed <= 0f)
            return false;

        ApplyWind(uid, body, flow, position, rotation, response, speed, lane);
        if (flow.Outlet)
        {
            wind.Spray[uid] = new PendingSpray(body, xform, flow.Breach - flow.Axis * 0.5f,
                flow.Axis, lane, _gameTiming.CurTime + TimeSpan.FromSeconds(0.5));
        }
        return true;
    }

    private void UpdateSpray(EntityUid grid, ItemWind wind, float tileScale, Matrix3x2 rotation)
    {
        var inverse = XformSystem.GetInvWorldMatrix(grid);
        var map = Transform(grid).MapUid;
        foreach (var (uid, spray) in wind.Spray)
        {
            var body = spray.Body;
            var xform = spray.Transform;
            if (!body.Running || !xform.Running || xform.Anchored || !body.Awake ||
                body.BodyType != BodyType.Dynamic || xform.MapUid != map ||
                xform.ParentUid != grid && xform.ParentUid != map || _gameTiming.CurTime > spray.Expires)
            {
                wind.Spray.Remove(uid);
                continue;
            }

            // Wait until even a rubber ball has cleared the frame. Grid parenting
            // can change before this point, including on rotated stations.
            var local = xform.ParentUid == grid ? xform.LocalPosition :
                Vector2.Transform(XformSystem.GetWorldPosition(uid), inverse);
            var offset = local * tileScale - spray.Edge;
            var depth = Vector2.Dot(offset, spray.Axis);
            if (depth < 0.33f)
                continue;

            wind.Spray.Remove(uid);
            var axis = Vector2.TransformNormal(spray.Axis, rotation);
            var velocity = body.LinearVelocity;
            if (depth > 1.5f || MathF.Abs(offset.X * spray.Axis.Y - offset.Y * spray.Axis.X) > 0.75f ||
                Vector2.Dot(velocity, axis) <= 0f)
                continue;

            // Redirect once into a filled 70-degree fan, preserving exit speed.
            var (sin, cos) = MathF.SinCos(spray.Lane * (35f * MathF.PI / 180f));
            var direction = axis * cos + new Vector2(-axis.Y, axis.X) * sin;
            _physics.SetLinearVelocity(uid, direction * velocity.Length(), body: body);
        }
    }

    private void ApplyWind(EntityUid uid, PhysicsComponent body, WindFlow flow, Vector2 position,
        Matrix3x2 rotation, float response, float speed, float lane)
    {
        // Ordinary loose items already clear tables. Avoid adding networked
        // components or touching the broadphase for those piles.
        if ((body.CollisionMask & (int)CollisionGroup.TableLayer) != 0 ||
            (body.CollisionLayer & (int)CollisionGroup.TableMask) != 0)
        {
            EnsureComp<BreachWindComponent>(uid);
            _carriedByWind.Add(uid);
        }

        if (_exposedGrilles.Count != 0)
            _windDriven.Add(uid);

        var direction = Vector2.TransformNormal(Vector2.Normalize(flow.Target + flow.Spread * lane - position), rotation);
        var velocity = body.LinearVelocity;
        if (Vector2.Dot(velocity, direction) < speed)
            _physics.SetLinearVelocity(uid, flow.Outlet ? direction * speed : Vector2.Lerp(velocity, direction * speed, response),
                wakeBody: !body.Awake, body: body);
    }
}
