using Robust.Shared.Configuration;

namespace Content.Shared._Starlight.CCVar;

public sealed partial class StarlightCCVars
{
    /// <summary>Use Monstermos venting flow to move loose items and unsecured mobs during decompression.</summary>
    public static readonly CVarDef<bool> ItemDecompression =
        CVarDef.Create("atmos.item_decompression", false, CVar.SERVERONLY);

    /// <summary>Minimum moles transferred through a tile per atmosphere cycle.</summary>
    public static readonly CVarDef<float> ItemDecompressionMinFlow =
        CVarDef.Create("atmos.item_decompression_min_flow", 3f, CVar.SERVERONLY);

    /// <summary>Target momentum per square root of excess flow at default resistance.</summary>
    public static readonly CVarDef<float> ItemDecompressionStrength =
        CVarDef.Create("atmos.item_decompression_strength", 7.5f, CVar.SERVERONLY);

    /// <summary>Maximum item speed induced by decompression in metres per second.</summary>
    public static readonly CVarDef<float> ItemDecompressionMaxSpeed =
        CVarDef.Create("atmos.item_decompression_max_speed", 19f, CVar.SERVERONLY);

    // Taken from https://github.com/RMC-14/RMC-14
    public static readonly CVarDef<bool> PhysicsActiveInputMoverEnabled =
        CVarDef.Create("physics.active_input_mover_enabled", true, CVar.REPLICATED | CVar.SERVER);

    /// <summary>
    /// solve mover velocities once per tick instead of every substep. input doesn't change mid-tick and
    /// only the last substep gets networked anyway, so the rest just coast. roughly halves the mover pass
    /// at substeps=2. left as a toggle in case the accel/friction feel ends up off. replicated so the
    /// client gates the same way, otherwise it mispredicts and you rubber-band.
    /// </summary>
    public static readonly CVarDef<bool> PhysicsMoverSubstepGating =
        CVarDef.Create("physics.mover_substep_gating", false, CVar.REPLICATED | CVar.SERVER);
}
