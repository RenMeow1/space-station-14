using System.Numerics;
using Content.Shared.Item;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.GameStates;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.Shared.Physics;
using SpriteTree = Robust.Shared.Physics.B2DynamicTree<Robust.Shared.Physics.ComponentTreeEntry<Robust.Client.GameObjects.SpriteComponent>>;

namespace Content.Client.Items.Systems;

/// <summary>
/// During mass movement, interpolate loose sprites between confirmed snapshots.
/// The extra snapshot lets us span grid exits without guessing the next parent.
/// </summary>
public sealed class ItemInterpolationSystem : EntitySystem
{
    [Dependency] private readonly IClientGameStateManager _states = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IConfigurationManager _config = default!;
    [Dependency] private readonly SpriteSystem _sprites = default!;
    [Dependency] private readonly SpriteTreeSystem _tree = default!;
    [Dependency] private readonly SharedTransformSystem _transforms = default!;

    private const int MinimumBatch = 64;
    private readonly Dictionary<EntityUid, (EntityCoordinates Position, Angle Rotation, DynamicTree.Proxy Proxy)> _sources = new();
    private readonly List<Motion> _motions = new();

    private readonly Dictionary<SpriteTree, Box2> _regions = new();
    private readonly Dictionary<EntityUid, int> _indices = new();
    private bool _prepareBounds;

    private struct Motion(EntityUid uid, TransformComponent transform, SpriteComponent sprite, Vector2 delta, Angle turn = default)
    {
        public DynamicTree.Proxy Proxy = DynamicTree.Proxy.Free;
        public Box2? Coverage;
        public readonly EntityUid Uid = uid;
        public readonly TransformComponent Transform = transform;
        public readonly SpriteComponent Sprite = sprite;
        public readonly EntityCoordinates Target = transform.Coordinates;
        public readonly Angle Rotation = transform.LocalRotation;
        public readonly Angle OriginalRotation = sprite.Rotation;
        public Angle AppliedRotation = sprite.Rotation;
        public readonly Angle Turn = turn;
        public readonly Vector2 Delta = delta;
        public readonly Vector2 Original = sprite.Offset;
        public Vector2 Applied = sprite.Offset;
    }

    public override void Initialize()
    {
        base.Initialize();
        UpdatesBefore.Add(typeof(TransformSystem));
        UpdatesBefore.Add(typeof(SpriteTreeSystem));

        _states.GameStateApplied += OnState;
    }

    public override void Shutdown()
    {
        _states.GameStateApplied -= OnState;
        Restore();
        base.Shutdown();
    }

    private void Restore()
    {
        foreach (var motion in _motions)
            RestoreSprite(motion);

        _motions.Clear();
    }

    private void RestoreSprite(in Motion motion)
    {
        if (motion.Sprite.Deleted || motion.Transform.Deleted)
            return;

        if (motion.Sprite.Offset == motion.Applied && motion.Applied != motion.Original)
            _sprites.SetOffset((motion.Uid, motion.Sprite), motion.Original);

        if (motion.Sprite.Rotation == motion.AppliedRotation && motion.AppliedRotation != motion.OriginalRotation)
            _sprites.SetRotation((motion.Uid, motion.Sprite), motion.OriginalRotation);

        _tree.QueueTreeUpdate(motion.Uid, motion.Sprite, motion.Transform);
    }

    private void OnState(GameStateAppliedArgs args)
    {
        // Remember the prior authoritative position even when the next snapshot
        // has no interpolation target (e.g. the item is leaving a grid).
        foreach (var motion in _motions)
            _sources.Add(motion.Uid, (motion.Target, motion.Rotation, motion.Proxy));

        Restore();
        if (_config.GetCVar(Robust.Shared.CVars.NetInterp) &&
            (_sources.Count != 0 || EntityManager.Count<ItemComponent>() >= MinimumBatch))
        {
            var query = EntityQueryEnumerator<ItemComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out _, out var xform))
            {
                var continuing = _sources.TryGetValue(uid, out var prior);
                if (!continuing && (!xform.ActivelyLerping || xform.NextPosition == null))
                    continue;

                if (xform.Anchored ||
                    xform.MapUid is not {} map || xform.ParentUid != map && xform.ParentUid != xform.GridUid ||
                    xform.ActivelyLerping && xform.PredictedLerp ||
                    !TryComp(uid, out SpriteComponent? sprite) || !sprite.Visible || sprite.NoRotation ||
                    HasComp<PointLightComponent>(uid) || !CanMoveSprite(xform))
                    continue;

                if (!continuing)
                {
                    // Hold the first frame at the snapshot position. Letting the
                    // engine move it here would interpolate the first step twice.
                    _motions.Add(new Motion(uid, xform, sprite, Vector2.Zero));
                    continue;
                }

                var (source, angle, proxy) = prior;
                var start = source.Position;
                if (source.EntityId != xform.ParentUid)
                {
                    if (!TryComp(source.EntityId, out TransformComponent? old) || old.MapUid != map ||
                        source.EntityId != map && source.EntityId != old.GridUid)
                        continue;

                    angle += _transforms.GetWorldRotation(old) - _transforms.GetWorldRotation(xform.ParentUid);
                    start = _transforms.WithEntityId(source, xform.ParentUid).Position;
                }

                var delta = start - xform.LocalPosition;
                if (delta.LengthSquared() is <= .000001f or >= 4f)
                    continue;

                var turn = Angle.ShortestDistance(xform.LocalRotation, angle);
                _motions.Add(new Motion(uid, xform, sprite, (-xform.LocalRotation).RotateVec(delta), turn) { Proxy = proxy });
            }
        }

        if (_sources.Count == 0 && _motions.Count < MinimumBatch)
            _motions.Clear();

        _sources.Clear();
        _prepareBounds = _motions.Count >= MinimumBatch;
    }

    private bool CanMoveSprite(TransformComponent transform)
    {
        using var children = transform.ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (HasComp<SpriteComponent>(child) ||
                HasComp<PointLightComponent>(child) || Transform(child).ChildCount != 0)
                return false;
        }

        return true;
    }

    // Let the engine handle insertion, removal and grid changes. Enlarge its
    // existing leaves once per state so intermediate frames need no reinsertion.
    private void PrepareBounds()
    {
        _tree.UpdateTreePositions();
        for (var i = 0; i < _motions.Count; i++)
        {
            var motion = _motions[i];
            if (motion.Delta == Vector2.Zero || motion.Turn != Angle.Zero ||
                motion.Sprite.Deleted || motion.Sprite.Tree is not {} tree ||
                motion.Sprite.TreeUid != motion.Target.EntityId)
                continue;

            var nodes = tree._b2Tree;
            // Indices can be recycled after removals or a grid crossing. Check
            // ownership in the current tree before reusing a previous index.
            if (OwnsLeaf(nodes, motion))
                continue;

            if (tree.GetNodeBounds((motion.Sprite, motion.Transform)) is not {} box)
                continue;

            _indices.Add(motion.Uid, i);
            _regions[nodes] = _regions.TryGetValue(nodes, out var region) ? region.Union(box) : box;
        }

        foreach (var (nodes, region) in _regions)
        {
            nodes.Query(region, uint.MaxValue, (proxy, entry) =>
            {
                if (_indices.TryGetValue(entry.Uid, out var index))
                {
                    var motion = _motions[index];
                    motion.Proxy = proxy;
                    _motions[index] = motion;
                }

                return true;
            });
        }

        // Mutate bounds only after all queries have finished.
        for (var i = 0; i < _motions.Count; i++)
        {
            var motion = _motions[i];
            if (motion.Delta == Vector2.Zero || motion.Turn != Angle.Zero ||
                motion.Sprite.Deleted || motion.Sprite.Tree is not {} tree ||
                motion.Sprite.TreeUid != motion.Target.EntityId ||
                !OwnsLeaf(tree._b2Tree, motion) ||
                tree._b2Tree.GetFatAabb(motion.Proxy) is not {} current)
                continue;

            var shift = motion.Rotation.RotateVec(motion.Delta);
            var swept = current.Union(current.Translated(shift)).Enlarged(.0001f);
            if (!current.Contains(swept))
                tree._b2Tree.EnlargeProxy(motion.Proxy, swept);

            motion.Coverage = swept;
            _motions[i] = motion;
        }

        _regions.Clear();
        _indices.Clear();
    }

    private static bool OwnsLeaf(SpriteTree tree, in Motion motion)
    {
        int index = motion.Proxy;
        return index >= 0 && index < tree.Capacity &&
               tree.GetUserData(motion.Proxy).Component == motion.Sprite;
    }

    public override void FrameUpdate(float frameTime)
    {
        if (_prepareBounds)
        {
            _prepareBounds = false;
            PrepareBounds();
        }

        var remaining = 1f - Math.Clamp((float) (_timing.TickRemainder / _timing.TickPeriod), 0f, 1f);
        for (var i = _motions.Count - 1; i >= 0; i--)
        {
            var motion = _motions[i];
            var xform = motion.Transform;
            var sprite = motion.Sprite;
            if (sprite.Deleted || xform.Deleted || sprite.Offset != motion.Applied ||
                sprite.Rotation != motion.AppliedRotation || xform.LocalRotation != motion.Rotation ||
                xform.Coordinates != motion.Target || xform.Anchored || xform.ActivelyLerping && xform.PredictedLerp)
            {
                RestoreSprite(motion);
                _motions[i] = _motions[^1];
                _motions.RemoveAt(_motions.Count - 1);
                continue;
            }

            // The engine removes inactive transforms from its frame queue.
            xform.ActivelyLerping = false;
            var offset = motion.Original + motion.Delta * remaining;
            if (motion.Turn != Angle.Zero)
            {
                Angle turn = motion.Turn * remaining;
                motion.AppliedRotation = motion.OriginalRotation + turn;
                _sprites.SetRotation((motion.Uid, sprite), motion.AppliedRotation);
                offset += turn.RotateVec(motion.Original) - motion.Original;
            }
            else if (offset == motion.Applied)
                continue;

            motion.Applied = offset;
            _motions[i] = motion;
            _sprites.SetOffset((motion.Uid, sprite), offset);
            // A layer or visibility change can replace the swept bounds mid-tick.
            if (motion.Coverage is not {} bounds || sprite.TreeUpdateQueued ||
                sprite.Tree is not {} tree || !OwnsLeaf(tree._b2Tree, motion) ||
                tree._b2Tree.GetFatAabb(motion.Proxy) != bounds)
                _tree.QueueTreeUpdate(motion.Uid, sprite, xform);
        }
    }
}
