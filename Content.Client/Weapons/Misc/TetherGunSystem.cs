using Content.Client.ContextMenu.UI;
using Content.Client.Interaction;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Content.Shared.Weapons.Misc;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.Player;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Client.Weapons.Misc;

public sealed partial class TetherGunSystem : SharedTetherGunSystem
{
    [Dependency] private IEyeManager _eyeManager = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IInputManager _input = default!;
    [Dependency] private SharedMapSystem _mapManager = default!;
    [Dependency] private IOverlayManager _overlay = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private MapSystem _mapSystem = default!;
    [Dependency] private SpriteSystem _sprite = default!;

    [Dependency] private SharedHandsSystem _activeHands = default!;
    [Dependency] private SharedAppearanceSystem _gunAppearance = default!;

    private EntityUid? _lastBallGun;
    private EntityCoordinates _lastBallTarget;

    public override void Initialize()
    {
        base.Initialize();
        CommandBinds.Builder
            .BindBefore(EngineKeyFunctions.Use, new PointerInputCmdHandler(FireBall, outsidePrediction: true),
                new[] { typeof(DragDropSystem), typeof(SharedInteractionSystem) })
            .BindBefore(EngineKeyFunctions.UseSecondary, new PointerInputCmdHandler(GrabBall, outsidePrediction: true),
                new[] { typeof(EntityMenuUIController) })
            .Register<TetherGunSystem>();
        SubscribeLocalEvent<TetheredComponent, ComponentStartup>(OnTetheredStartup);
        SubscribeLocalEvent<TetheredComponent, ComponentShutdown>(OnTetheredShutdown);
        SubscribeLocalEvent<TetherGunComponent, AfterAutoHandleStateEvent>(OnAfterState);
        SubscribeLocalEvent<ForceGunComponent, AfterAutoHandleStateEvent>(OnAfterState);
        _overlay.AddOverlay(new TetherGunOverlay(EntityManager));
    }

    private bool FireBall(in PointerInputCmdHandler.PointerInputCmdArgs args)
        => HandleBallInput(args.Coordinates, GravityBallAction.Fire);

    private bool GrabBall(in PointerInputCmdHandler.PointerInputCmdArgs args)
        => HandleBallInput(args.Coordinates, GravityBallAction.GrabOrDrop);

    private bool HandleBallInput(EntityCoordinates coordinates, GravityBallAction action)
    {
        if (_player.LocalEntity is not {} player ||
            !_activeHands.TryGetActiveItem(player, out var active) ||
            !HasComp<GravityBallGunComponent>(active) || !coordinates.IsValid(EntityManager))
            return false;

        _lastBallGun = null;
        RaiseNetworkEvent(new GravityBallAimEvent(GetNetEntity(active.Value), GetNetCoordinates(coordinates), action));
        return true;
    }

    private void OnAfterState(EntityUid uid, BaseForceGunComponent component, ref AfterAutoHandleStateEvent args)
    {
        if (!TryComp<SpriteComponent>(component.Tethered, out var sprite))
            return;

        _sprite.SetColor((component.Tethered.Value, sprite), component.LineColor);
    }

    public override void Shutdown()
    {
        CommandBinds.Unregister<TetherGunSystem>();
        base.Shutdown();
        _overlay.RemoveOverlay<TetherGunOverlay>();
    }

    protected override bool CanTether(EntityUid uid, BaseForceGunComponent component, EntityUid target, EntityUid? user)
    {
        // Need powercells predicted sadly :<
        return false;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_timing.IsFirstTimePredicted)
            return;

        var player = _player.LocalEntity;

        if (player == null || !_activeHands.TryGetActiveItem(player.Value, out var active))
            return;

        var ball = HasComp<GravityBallGunComponent>(active) &&
                   _gunAppearance.TryGetData<bool>(active.Value, TetherVisualsStatus.Key, out var holding) && holding;
        if (!ball)
            _lastBallGun = null;

        if (!ball && !HasComp<TetherGunComponent>(active))
            return;

        var mousePos = _input.MouseScreenPosition;
        var mouseWorldPos = _eyeManager.PixelToMap(mousePos);

        if (mouseWorldPos.MapId == MapId.Nullspace)
            return;

        EntityCoordinates coords;

        if (_mapManager.TryFindGridAt(mouseWorldPos, out var gridUid, out _))
        {
            coords = TransformSystem.ToCoordinates(gridUid, mouseWorldPos);
        }
        else
        {
            coords = TransformSystem.ToCoordinates(_mapSystem.GetMap(mouseWorldPos.MapId), mouseWorldPos);
        }

        const float bufferDistance = 0.1f;

        if (ball)
        {
            // Send one target per movement, independent of the number of held items.
            if (_lastBallGun == active && coords.EntityId == _lastBallTarget.EntityId &&
                (coords.Position - _lastBallTarget.Position).LengthSquared() < bufferDistance * bufferDistance)
                return;

            _lastBallGun = active;
            _lastBallTarget = coords;
            RaiseNetworkEvent(new GravityBallAimEvent(GetNetEntity(active.Value), GetNetCoordinates(coords)));
            return;
        }

        if (!TryGetTetherGun(player.Value, out _, out var gun) || gun.TetherEntity == null)
            return;

        if (TryComp(gun.TetherEntity, out TransformComponent? tetherXform) &&
            tetherXform.Coordinates.TryDistance(EntityManager, TransformSystem, coords, out var distance) &&
            distance < bufferDistance)
        {
            return;
        }

        RaisePredictiveEvent(new RequestTetherMoveEvent()
        {
            Coordinates = GetNetCoordinates(coords)
        });
    }

    private void OnTetheredStartup(EntityUid uid, TetheredComponent component, ComponentStartup args)
    {
        if (!TryComp<SpriteComponent>(uid, out var sprite))
        {
            return;
        }

        if (TryComp<ForceGunComponent>(component.Tetherer, out var force))
        {
            _sprite.SetColor((uid, sprite), force.LineColor);
        }
        else if (TryComp<TetherGunComponent>(component.Tetherer, out var tether))
        {
            _sprite.SetColor((uid, sprite), tether.LineColor);
        }
    }

    private void OnTetheredShutdown(EntityUid uid, TetheredComponent component, ComponentShutdown args)
    {
        if (!TryComp<SpriteComponent>(uid, out var sprite))
            return;

        _sprite.SetColor((uid, sprite), Color.White);
    }
}
