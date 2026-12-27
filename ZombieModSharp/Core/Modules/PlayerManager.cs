using Sharp.Shared.GameEntities;
using Sharp.Shared.Objects;
using Sharp.Shared.Types;
using ZombieModSharp.Abstractions;
using ZombieModSharp.Abstractions.Entities;

namespace ZombieModSharp.Core.Modules;

public class PlayerManager : IPlayerManager
{
    private Dictionary<IGameClient, Player> _players { get; set; } = new();

    public PlayerManager()
    {
        _players = new Dictionary<IGameClient, Player>();
    }

    public Player GetOrCreatePlayer(IGameClient? client)
    {
        if(client == null)
        {
            throw new ArgumentNullException(nameof(client));
        }
        
        if (_players.TryGetValue(client, out var player))
        {
            // An invalid client must never replace the stored key.
            if (ReferenceEquals(player.Client, client) || !client.IsValid)
                return player;

            // ModSharp disposes every client object on map change and creates new ones, but the new object
            // still equals the disposed one (equality reads the shared native pointer), so swap the key here.
            _players.Remove(client);

            if (player.BelongsTo(client))
                player.Client = client;
            else
                player = new Player(client);

            _players.Add(client, player);
            return player;
        }

        player = new Player(client);

        // Don't track clients that already left (e.g. from a delayed timer).
        if (client.IsValid)
            _players.Add(client, player);

        return player;
    }

    public Dictionary<IGameClient, Player> GetAllPlayers()
    {
        // Snapshot of usable clients only. Disposed entries stay stored so that a player's
        // settings survive the map change until GetOrCreatePlayer swaps the key.
        return _players.Where(p => p.Key.IsValid).ToDictionary(p => p.Key, p => p.Value);
    }

    public void RemovePlayer(IGameClient client)
    {
        _players.Remove(client);
    }
}

// Enhanced ZMPlayer class with all the merged functionality
public class Player
{
    private readonly ulong _steamId;
    private readonly ushort _userId;

    public Player(IGameClient client)
    {
        Client = client;

        // These read native memory, which may be gone for an invalid client.
        if (client.IsValid)
        {
            _steamId = client.SteamId;
            _userId = client.UserId;
        }

        IsZombie = false;
        MotherZombieStatus = MotherZombieStatus.None;
    }

    // The client object currently used as the key in PlayerManager.
    internal IGameClient Client { get; set; }

    // Bots have no SteamID, so they are matched by UserID instead.
    internal bool BelongsTo(IGameClient client)
        => _steamId == client.SteamId && (_steamId != 0 || _userId == client.UserId);

    // Core zombie state
    public bool IsZombie { get; set; } = false;
    public MotherZombieStatus MotherZombieStatus { get; set; } = MotherZombieStatus.None;
    
    // Spawn information
    public Vector? SpawnPoint { get; set; } = null;
    public Vector? SpawnRotation { get; set; } = null;

    // player classes
    public ClassAttribute? HumanClass { get; set; }
    public ClassAttribute? ZombieClass { get; set; }
    public ClassAttribute? ActiveClass { get; set; }

    // Convenience methods
    public bool IsHuman() => !IsZombie;
    public bool IsInfected() => IsZombie;

    // sound section.
    public bool SoundEnabled { get; set; }
    public int SoundVolume { get; set; } = 100;
    public Guid MoanTimer { get; set; }
    public float ZombiePainTime { get; set; }

    // weapon purchase count
    public Dictionary<string, int> PurchaseHistory { get; set; } = [];

    // Top defender and Top infection.
    public int TotalDamage { get; set; }
    public int TotalInfect { get; set; }
    public bool AllowExtraGrenade { get; set; } = false;
    public bool MotherZombieImmune { get; set; } = false;

    public Guid RegenerationTimer { get; set; } = Guid.Empty;
    public int LeaderVoteCount { get; set; } = 0;
    public IGameClient? LeaderVotedTarget { get; set; } = null;
    public bool InfiniteAmmo { get; set; } = false;
    public int InfiniteAmmoUsesThisRound { get; set; } = 0;
    public bool PowerKnifeActive { get; set; } = false;
    public int PowerKnifeUsesThisRound { get; set; } = 0;
}
