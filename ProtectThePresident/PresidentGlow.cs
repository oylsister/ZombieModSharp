using Sharp.Shared;
using Sharp.Shared.Enums;
using Sharp.Shared.GameEntities;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Sharp.Shared.Types;

namespace ProtectThePresident;

/// <summary>
/// The glow around the president. Same technique as ZombieModSharp's GlowServices: an invisible relay prop
/// follows the pawn, and a glowing prop follows the relay. Everyone except the president sees it.
/// </summary>
internal sealed class PresidentGlow(ISharedSystem sharedSystem)
{
    private const string GlowColor = "255 215 0 255";

    private readonly IEntityManager _entities = sharedSystem.GetEntityManager();
    private readonly ITransmitManager _transmit = sharedSystem.GetTransmitManager();

    private IBaseModelEntity? _relay;
    private IBaseModelEntity? _glow;

    public bool Create(IGameClient president, IPlayerPawn pawn)
    {
        Remove();

        var model = pawn.GetBodyComponent()?.GetSceneNode()?.AsSkeletonInstance?.GetModelState()?.ModelName;
        if (string.IsNullOrEmpty(model))
            return false;

        _relay = _entities.SpawnEntitySync<IBaseModelEntity>("prop_dynamic", new Dictionary<string, KeyValuesVariantValueItem>
        {
            { "model", model },
            { "spawnflags", 256 },
            { "rendermode", (int)RenderMode.None },
            { "disablereceiveshadows", true },
            { "disableshadows", true },
            { "renderamt", 0 }
        });

        _glow = _entities.SpawnEntitySync<IBaseModelEntity>("prop_dynamic", new Dictionary<string, KeyValuesVariantValueItem>
        {
            { "model", model },
            { "spawnflags", 256 },
            { "disablereceiveshadows", true },
            { "disableshadows", true },
            { "glowcolor", GlowColor },
            { "glowrangemin", 0 },
            { "glowrange", 0 },
            { "glowteam", -1 },
            { "glowstate", 3 },
            { "renderamt", 0 },
            { "mindist", 0 },
            { "maxdist", 25565 }
        });

        if (_relay == null || _glow == null)
        {
            Remove();
            return false;
        }

        _relay.AcceptInput("FollowEntity", pawn, null, "!activator");
        _glow.AcceptInput("FollowEntity", _relay, null, "!activator");

        HideFrom(_relay, president);
        HideFrom(_glow, president);
        return true;
    }

    public void Remove()
    {
        Kill(_glow);
        Kill(_relay);
        Forget();
    }

    /// <summary>Drops the references without touching the entities (the map is unloading).</summary>
    public void Forget()
    {
        _glow = null;
        _relay = null;
    }

    // Visible by default, so players who join later see the glow as well.
    private void HideFrom(IBaseModelEntity entity, IGameClient client)
    {
        _transmit.AddEntityHooks(entity, true);
        _transmit.SetEntityState(entity.Index, client.ControllerIndex, false, -1);
    }

    private static void Kill(IBaseModelEntity? entity)
    {
        if (entity != null && entity.IsValidEntity)
            entity.AcceptInput("Kill");
    }
}
