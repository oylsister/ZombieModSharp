using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sharp.Modules.AdminManager.Shared;
using Sharp.Shared;
using Sharp.Shared.Enums;
using Sharp.Shared.Listeners;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Sharp.Shared.Types;
using ZombieModSharp.Shared;

namespace ProtectThePresident;

/// <summary>
/// Protect the President: a one-round mode for ZombieModSharp. Once the infection starts a random human becomes
/// president; if the president dies or gets infected, every remaining human is slain and the round is failed.
/// </summary>
public sealed class Program : IModSharpModule, IEventListener, IClientListener, IGameListener
{
    public string DisplayName => "Protect The President";
    public string DisplayAuthor => "Oylsister";

    // Must match the assembly name: ModSharp uses it to clean up the commands when this module unloads.
    private const string ModuleIdentity = "ProtectThePresident";
    private const string Prefix = " \x04[Protect Mr.President]\x01";
    private const string Usage = "Usage: vipmode <0-1>";

    /// <summary>The mode can't be enabled once the round has been running for longer than this.</summary>
    private const double EnableTimeLimit = 90.0;

    private readonly IModSharp _modSharp;
    private readonly IClientManager _clients;
    private readonly IEventManager _events;
    private readonly ISharpModuleManager _modules;
    private readonly ILogger<Program> _logger;
    private readonly PresidentGlow _glow;

    private IModSharpModuleInterface<IAdminManager>? _admin;
    private IModSharpModuleInterface<IInfectShared>? _infect;

    private bool _enabled;
    private bool _roundEnded;

    // Null until the first round_start is seen (e.g. the module was loaded mid-round).
    private double? _roundStartTime;
    private IGameClient? _president;

    int IEventListener.ListenerVersion => IEventListener.ApiVersion;
    int IEventListener.ListenerPriority => 0;
    int IClientListener.ListenerVersion => IClientListener.ApiVersion;
    int IClientListener.ListenerPriority => 0;
    int IGameListener.ListenerVersion => IGameListener.ApiVersion;
    int IGameListener.ListenerPriority => 0;

    private IInfectShared? Infect => _infect is { IsAvailable: true } module ? module.Instance : null;

    public Program(ISharedSystem sharedSystem,
        string dllPath,
        string sharpPath,
        Version? version,
        IConfiguration configuration,
        bool hotReload)
    {
        _modSharp = sharedSystem.GetModSharp();
        _clients = sharedSystem.GetClientManager();
        _events = sharedSystem.GetEventManager();
        _modules = sharedSystem.GetSharpModuleManager();
        _logger = sharedSystem.GetLoggerFactory().CreateLogger<Program>();
        _glow = new PresidentGlow(sharedSystem);
    }

    #region Module lifecycle

    public bool Init()
    {
        _events.InstallEventListener(this);
        _events.HookEvent("player_death");
        _events.HookEvent("round_start");
        _events.HookEvent("round_end");

        _clients.InstallClientListener(this);
        _modSharp.InstallGameListener(this);
        return true;
    }

    public void OnAllModulesLoaded() => ResolveModules();

    public void OnLibraryConnected(string name) => ResolveModules();

    public void OnLibraryDisconnect(string name)
    {
        if (_admin is { IsAvailable: false })
            _admin = null;

        if (_infect is { IsAvailable: false })
        {
            // The mode can't work without ZombieModSharp.
            _infect = null;
            Stop();
        }
    }

    public void Shutdown()
    {
        Stop();

        if (Infect is { } infect)
            infect.OnClientInfect -= OnClientInfect;

        _infect = null;

        _modSharp.RemoveGameListener(this);
        _clients.RemoveClientListener(this);
        _events.RemoveEventListener(this);
    }

    /// <summary>Safe to call repeatedly, e.g. when one of the modules loads late.</summary>
    private void ResolveModules()
    {
        if (_admin is not { IsAvailable: true })
        {
            _admin = _modules.GetOptionalSharpModuleInterface<IAdminManager>(IAdminManager.Identity);

            if (_admin is { IsAvailable: true })
                _admin.Instance?.GetCommandRegistry(ModuleIdentity)
                    .RegisterAdminCommand("vipmode", OnVipModeCommand, ["admin:slay"]);
            else
                _logger.LogWarning("AdminManager is not loaded; !vipmode will not work until it is.");
        }

        if (Infect == null)
        {
            _infect = _modules.GetOptionalSharpModuleInterface<IInfectShared>(IInfectShared.Identity);

            if (Infect is { } infect)
                infect.OnClientInfect += OnClientInfect;
            else
                _logger.LogWarning("ZombieModSharp is not loaded; !vipmode will not work until it is.");
        }
    }

    #endregion

    #region Command

    private void OnVipModeCommand(IGameClient? client, StringCommand command)
    {
        if (command.ArgCount < 1 || !int.TryParse(command.GetArg(1), out var arg) || arg is < 0 or > 1)
        {
            Reply(client, Usage);
            return;
        }

        var enable = arg == 1;

        if (enable == _enabled)
        {
            Reply(client, $"Protect the President is already {(enable ? "enabled" : "disabled")}.");
            return;
        }

        if (!enable)
        {
            Stop();
            Announce("Protect the President has been\x07 disabled\x01.");
            return;
        }

        if (Infect == null)
        {
            Reply(client, "ZombieModSharp is not available.");
            return;
        }

        if (_roundEnded)
        {
            Reply(client, "The round is already over, wait for the next one to start.");
            return;
        }

        if (_modSharp.EngineTime() - _roundStartTime > EnableTimeLimit)
        {
            Reply(client, $"The round started more than {EnableTimeLimit} seconds ago, it is too late to enable this mode.");
            return;
        }

        if (GetLivingHumans().Count == 0)
        {
            Reply(client, "There are no living humans to become the president.");
            return;
        }

        _enabled = true;
        Announce("Protect the President has been\x05 enabled\x01 for this round! If the president falls, all humans die.");

        // Picks the president right away when the infection is already running.
        UpdateState();
    }

    #endregion

    #region Game callbacks

    public void FireGameEvent(IGameEvent e)
    {
        switch (e.Name)
        {
            case "player_death":
                QueueUpdate();
                break;

            case "round_start":
                _roundEnded = false;
                _roundStartTime = _modSharp.EngineTime();
                Stop();
                break;

            case "round_end":
                _roundEnded = true;

                // When the president was the last human, the round ends before the queued update runs.
                if (_president is { IsValid: true } president && !IsLivingHuman(president))
                    AnnounceFailure(president);

                Stop();
                break;
        }
    }

    // Raised before the infection is applied (and it can still be blocked), so look at the result afterwards.
    // By then every mother zombie of the first infection has been turned too.
    private EHookAction OnClientInfect(IGameClient client, IGameClient? attacker, bool motherzombie, bool force)
    {
        QueueUpdate();
        return EHookAction.Ignored;
    }

    public void OnClientDisconnecting(IGameClient client, NetworkDisconnectionReason reason)
    {
        if (_president == null || !client.Equals(_president))
            return;

        Announce($"President\x05 {client.Name}\x01 has left the game.");
        SelectPresident(client);
    }

    public void OnGameDeactivate()
    {
        _glow.Forget();
        Stop();
        _roundEnded = false;
        _roundStartTime = null;
    }

    #endregion

    #region Mode

    private void QueueUpdate()
    {
        if (_enabled)
            _modSharp.InvokeFrameAction(UpdateState);
    }

    private void UpdateState()
    {
        if (!_enabled)
            return;

        if (_president is not { IsValid: true })
        {
            if (IsInfectionRunning())
                SelectPresident();

            return;
        }

        if (!IsLivingHuman(_president))
            FailRound(_president);
    }

    private void SelectPresident(IGameClient? leaving = null)
    {
        _glow.Remove();
        _president = null;

        var candidates = GetLivingHumans();

        if (leaving != null)
            candidates.RemoveAll(c => c.Equals(leaving));

        if (candidates.Count == 0)
        {
            Stop();
            Announce("No human is left to become the president. Protect the President has been stopped.");
            return;
        }

        var president = candidates[Random.Shared.Next(candidates.Count)];
        _president = president;

        if (president.GetPlayerController()?.GetPlayerPawn() is not { } pawn || !_glow.Create(president, pawn))
            _logger.LogWarning("Could not create the glow for president {Name}", president.Name);

        Announce($"\x05{president.Name}\x01 is the president! Protect them at all costs.");
        president.Print(HudPrintChannel.Center, "You are the president! Stay alive!");
    }

    private void FailRound(IGameClient president)
    {
        // Stop first: slaying raises player_death and may end the round while we are still in the loop.
        Stop();
        AnnounceFailure(president);

        // ZombieModSharp ends the round as a zombie win once the last human is dead.

        _modSharp.PushTimer(() => {
            foreach (var human in GetLivingHumans())
                human.GetPlayerController()?.GetPlayerPawn()?.Slay();
        }
        , 4.0f, GameTimerFlags.StopOnRoundEnd|GameTimerFlags.StopOnMapEnd);
    }

    private void Stop()
    {
        _enabled = false;
        _president = null;
        _glow.Remove();
    }

    #endregion

    #region Helpers

    private bool IsInfectionRunning()
        => Infect is { } infect && _clients.GetGameClients(true).Any(c => !c.IsHltv && infect.IsClientInfect(c));

    private List<IGameClient> GetLivingHumans()
        => _clients.GetGameClients(true).Where(IsLivingHuman).ToList();

    private bool IsLivingHuman(IGameClient client)
        => client is { IsValid: true, IsHltv: false }
           && client.GetPlayerController() is { Team: CStrikeTeam.CT } controller
           && controller.GetPlayerPawn() is { IsAlive: true }
           && Infect?.IsClientHuman(client) == true;

    private void AnnounceFailure(IGameClient president)
    {
        Announce($"\x07Round failed!\x01 President\x05 {president.Name}\x01 has fallen.");
        _modSharp.PrintChannelAll(HudPrintChannel.Center, "Round failed! The president has fallen.");
    }

    private void Announce(string text)
        => _modSharp.PrintChannelAll(HudPrintChannel.Chat, $"{Prefix} {text}");

    private static void Reply(IGameClient? client, string text)
    {
        if (client == null)
            Console.WriteLine(text);
        else
            client.Print(HudPrintChannel.Chat, $"{Prefix} {text}");
    }

    #endregion
}
