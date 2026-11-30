using Microsoft.Xna.Framework;
using StardewValley;
using StardewAI.Companion.Mod.Adapters;
using StardewAI.Companion.Mod.Avatar;
using StardewAI.Companion.Mod.Domain;
using StardewAI.Companion.Mod.Navigation;
using StardewAI.Companion.Mod.Observation;
using StardewAI.Companion.Mod.Transport;

namespace StardewAI.Companion.Mod.Execution;

/// <summary>
/// Top-level coordinator implementing ITransportHandler to bridge the production
/// Transport subsystem with the independent Mechanics Actor and tick-driven execution
/// state machines (water-zone, harvest-zone, deposit-chest, organize-chest).
/// </summary>
public sealed partial class CompanionMechanicsCoordinator : ITransportHandler
{
    private const int MaxReportedMatureCrops = 64;
    private const int MaxReportedChests = 16;
    private const int MaxReportedMachines = 48;
    private const int MaxReportedAnimalBuildings = 12;
    private const int MaxReportedAnimals = 60;
    private const int MaxReportedRefillTiles = 16;
    private const int MaxReportedGroundItems = 48;
    private const int MaxReportedChoppableTrees = 24;
    private const int MaxReportedPlayerItems = 40;

    private readonly IFarmerActor _actor;
    private readonly CompanionAvatar? _avatar;
    private readonly IWorldObserver _observer;
    private readonly SameMapNavigator _navigator;
    private readonly IWateringCanAdapter _adapter;
    private readonly WaterZoneStateMachine _stateMachine;
    private readonly HarvestZoneStateMachine? _harvestMachine;
    private readonly ChestActionStateMachine? _chestMachine;
    private readonly IHoeAdapter? _hoeAdapter;
    private readonly IPlantAdapter? _plantAdapter;
    private readonly HoeZoneStateMachine? _hoeMachine;
    private readonly PlantZoneStateMachine? _plantMachine;
    private readonly IShippingAdapter? _shippingAdapter;
    private readonly ShippingStateMachine? _shippingMachine;
    private readonly IPurchaseAdapter? _purchaseAdapter;
    private readonly PurchaseStateMachine? _purchaseMachine;
    private readonly INativeActionAdapter? _nativeActionAdapter;
    private readonly NativeActionStateMachine? _nativeActionMachine;
    private readonly IWorldMapGraph _mapGraph;
    private readonly NavigationStateMachine _navigationMachine;
    private WaitStateMachine? _waitMachine;
    private readonly object _taskLock = new();

    private ITransportServer? _transportServer;
    private EnvelopeDto? _currentExecuteEnvelope;
    private string? _currentExecuteCommandId;
    private WaterZoneResult? _lastResult;
    private SkillResultPayload? _lastSkillResultPayload;
    private SkillExecutePayload? _restRequest;
    private EnvelopeDto? _restEnvelope;

    private void FinishRest(string status, string? error = null)
    {
        if (_restRequest is not { } request) return;
        var envelope = _restEnvelope;
        _restRequest = null;
        _restEnvelope = null;
        // A failed explicit daytime-rest command must release its navigator.
        // Otherwise the next game-clock tick silently resumes the old trip and
        // pauses/cancels the model's replacement action after a terminal result.
        if (status != "succeeded" && Rest.IsDaytimeRest) Rest.Wake();
        var result = new SkillResultPayload(request.CommandId, request.TaskId, status,
            status == "succeeded" ? 1 : 0, 0, status == "failed" ? 1 : 0, _observer.WorldRevision, new(),
            SkillId: "rest", Details: new Dictionary<string, object> { ["stamina"] = _actor.Stamina,
                ["targetStamina"] = request.Parameters.TargetStamina!.Value, ["restState"] = Rest.State,
                ["finalLocation"] = _actor.LocationName,
                ["finalTile"] = new TileCoord(_actor.Tile.X, _actor.Tile.Y) },
            Error: error == null ? null : new SkillResultError("REST_INTERRUPTED", error, null, false));
        _currentExecuteEnvelope = envelope;
        CompleteExecution(result);
    }

    private readonly HashSet<string> _cancelledTaskIds = new();

    public CompanionRestController Rest { get; }
    public bool HasRestTask => _restRequest != null;

    public bool PauseRestTask()
    {
        if (_restRequest == null || Rest.TaskPaused) return false;
        Rest.TaskPaused = true;
        _actor.Halt();
        return true;
    }

    public bool ResumeRestTask()
    {
        if (_restRequest == null || !Rest.TaskPaused) return false;
        Rest.TaskPaused = false;
        return true;
    }

    public bool CancelRestTask()
    {
        if (_restRequest == null) return false;
        Rest.Wake();
        FinishRest("cancelled");
        return true;
    }
    public StardewAI.Companion.Mod.PlayerMode.PlayerControlAuthority? PlayerAuthority { get; set; }
    private PlayerSleepStateMachine? _sleepMachine;
    private PlayerChestObservationMachine? _chestObservation;
    private PlayerEatingMachine? _eatingMachine;
    private bool _sleepCompletionBound;
    private string _sleepSkillId = "sleep";
    public Func<bool>? PresetBusinessAllowed { get; set; }
    public Func<bool>? ConnectionActionsAllowed { get; set; }
    public IFarmerActor Actor => _actor;
    public CompanionAvatar? Avatar => _avatar;
    public WaterZoneStateMachine StateMachine => _stateMachine;
    public HarvestZoneStateMachine? HarvestMachine => _harvestMachine;
    public ChestActionStateMachine? ChestMachine => _chestMachine;
    public HoeZoneStateMachine? HoeMachine => _hoeMachine;
    public PlantZoneStateMachine? PlantMachine => _plantMachine;
    public ShippingStateMachine? ShippingMachine => _shippingMachine;
    public PurchaseStateMachine? PurchaseMachine => _purchaseMachine;
    public NativeActionStateMachine? NativeActionMachine => _nativeActionMachine;
    public NavigationStateMachine NavigationMachine => _navigationMachine;
    public IWorldMapGraph MapGraph => _mapGraph;
    public WaterZoneResult? LastResult => _lastResult;
    public SkillResultPayload? LastSkillResultPayload => _lastSkillResultPayload;

    /// <summary>
    /// The currently executing state machine (any skill), or null when idle.
    /// </summary>
    public ISkillExecutionMachine? ActiveMachine
    {
        get
        {
            if (_waitMachine?.IsExecuting == true) return _waitMachine;
            if (extensionMachine?.IsExecuting == true) return extensionMachine;
            if (_fishingMachine?.IsExecuting == true) return _fishingMachine;
            if (_combatMachine?.IsExecuting == true) return _combatMachine;
            if (_eatingMachine?.IsExecuting == true) return _eatingMachine;
            if (_chestObservation?.IsExecuting == true) return _chestObservation;
            if (_sleepMachine?.IsExecuting == true) return _sleepMachine;
            if (_stateMachine.IsExecuting) return _stateMachine;
            if (_harvestMachine?.IsExecuting == true) return _harvestMachine;
            if (_chestMachine?.IsExecuting == true) return _chestMachine;
            if (_hoeMachine?.IsExecuting == true) return _hoeMachine;
            if (_plantMachine?.IsExecuting == true) return _plantMachine;
            if (_shippingMachine?.IsExecuting == true) return _shippingMachine;
            if (_purchaseMachine?.IsExecuting == true) return _purchaseMachine;
            if (_nativeActionMachine?.IsExecuting == true) return _nativeActionMachine;
            if (_navigationMachine?.IsExecuting == true) return _navigationMachine;
            return null;
        }
    }

    /// <summary>
    /// Raised after ANY skill execution reaches a terminal state (used for actor-state persistence).
    /// </summary>
    public event Action? OnExecutionCompleted;

    public event Action? OnInventoryChanged;

    public event Action<string>? OnNotification;

    /// <summary>
    /// Structured progress from the native action state machine (Q5): action, real
    /// phase, completed/total and reasonCode. Never a fabricated percentage.
    /// </summary>
    public event Action<NativeActionProgress>? OnNativeActionProgress;

    /// <summary>Last structured native progress observed, or null when none ran.</summary>
    public NativeActionProgress? LastNativeProgress => _nativeActionMachine?.LastProgress;

    public CompanionMechanicsCoordinator(
        IFarmerActor actor,
        IWorldObserver observer,
        SameMapNavigator navigator,
        IWateringCanAdapter adapter,
        CompanionAvatar? avatar = null,
        Action<string, StardewModdingAPI.LogLevel>? log = null,
        IHarvestAdapter? harvestAdapter = null,
        IChestAdapter? chestAdapter = null,
        IHoeAdapter? hoeAdapter = null,
        IPlantAdapter? plantAdapter = null,
        IShippingAdapter? shippingAdapter = null,
        IWorldMapGraph? mapGraph = null,
        IPurchaseAdapter? purchaseAdapter = null,
        INativeActionAdapter? nativeActionAdapter = null)
    {
        _actor = actor ?? throw new ArgumentNullException(nameof(actor));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _avatar = avatar;
        _log = log;

        _stateMachine = new WaterZoneStateMachine(_actor, _observer, _navigator, _adapter, _avatar, log);
        _stateMachine.OnCompleted += HandleWaterZoneCompleted;
        _stateMachine.OnNotification += msg => OnNotification?.Invoke(msg);

        if (harvestAdapter is not null)
        {
            _harvestMachine = new HarvestZoneStateMachine(_actor, _observer, _navigator, harvestAdapter, _avatar, log);
            _harvestMachine.OnCompleted += HandleHarvestZoneCompleted;
            _harvestMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (chestAdapter is not null)
        {
            _chestMachine = new ChestActionStateMachine(_actor, _observer, _navigator, chestAdapter, _avatar, log);
            _chestMachine.OnCompleted += HandleChestActionCompleted;
            _chestMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (hoeAdapter is not null)
        {
            _hoeAdapter = hoeAdapter;
            _hoeMachine = new HoeZoneStateMachine(_actor, _observer, _navigator, hoeAdapter, _avatar, log);
            _hoeMachine.OnCompleted += HandleHoeZoneCompleted;
            _hoeMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (plantAdapter is not null)
        {
            _plantAdapter = plantAdapter;
            _plantMachine = new PlantZoneStateMachine(_actor, _observer, _navigator, plantAdapter, _avatar, log);
            _plantMachine.OnCompleted += HandlePlantZoneCompleted;
            _plantMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (shippingAdapter is not null)
        {
            _shippingAdapter = shippingAdapter;
            _shippingMachine = new ShippingStateMachine(_actor, _observer, _navigator, shippingAdapter, _avatar, log);
            _shippingMachine.OnCompleted += HandleShippingCompleted;
            _shippingMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (purchaseAdapter is not null)
        {
            _purchaseAdapter = purchaseAdapter;
            _purchaseMachine = new PurchaseStateMachine(_actor, _observer, purchaseAdapter, _avatar, log);
            _purchaseMachine.OnCompleted += HandlePurchaseCompleted;
            _purchaseMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        }

        if (nativeActionAdapter is not null)
        {
            _nativeActionAdapter = nativeActionAdapter;
            _nativeActionMachine = new NativeActionStateMachine(_actor, _observer, _navigator, nativeActionAdapter, _avatar, log);
            _nativeActionMachine.OnCompleted += HandleNativeActionCompleted;
            _nativeActionMachine.OnNotification += msg => OnNotification?.Invoke(msg);
            _nativeActionMachine.OnProgress += progress => OnNativeActionProgress?.Invoke(progress);
        }

        _mapGraph = mapGraph ?? new WorldMapGraph(null, log);
        _navigationMachine = new NavigationStateMachine(_actor, _observer, _navigator, _mapGraph, _avatar, log);
        _navigationMachine.OnCompleted += HandleNavigationCompleted;
        _navigationMachine.OnNotification += msg => OnNotification?.Invoke(msg);
        Rest = new CompanionRestController(_actor, new NavigationStateMachine(_actor, _observer, _navigator, _mapGraph, _avatar, log));
    }

    private readonly Action<string, StardewModdingAPI.LogLevel>? _log;

    private void Log(string message, StardewModdingAPI.LogLevel level = StardewModdingAPI.LogLevel.Info) => _log?.Invoke(message, level);

    public void SetTransportServer(ITransportServer server)
    {
        _transportServer = server ?? throw new ArgumentNullException(nameof(server));
    }

    /// <summary>
    /// Drives every execution state machine by one tick (each no-ops when idle).
    /// Called every game update tick from SMAPI UpdateTicked.
    /// </summary>
    public void Update(GameTime? time, long tickCount)
    {
        _waitMachine?.Update(time, tickCount);
        extensionMachine?.Update(time, tickCount);
        if (_actor is PlayerActor binding && !binding.BindingValid) { _eatingMachine?.Update(time, tickCount); PlayerAuthority?.Release("actor-binding-lost"); return; }
        if (!ActorGuards.IsPlayerBound(_actor)) Rest.Update(time, tickCount, ActiveMachine);
        if (_restRequest != null)
        {
            if (!Rest.IsResting) FinishRest("succeeded");
            else if (!Rest.IsDaytimeRest || Rest.State == "waiting-for-bed")
                FinishRest("failed", Rest.Reason ?? "Nighttime sleep began.");
        }
        _sleepMachine?.Update(time, tickCount);
        _chestObservation?.Update(time,tickCount);
        _fishingMachine?.Update(time,tickCount);
        _combatMachine?.Update(time,tickCount);
        _eatingMachine?.Update(time,tickCount);
        _stateMachine.Update(time, tickCount);
        _harvestMachine?.Update(time, tickCount);
        _chestMachine?.Update(time, tickCount);
        _hoeMachine?.Update(time, tickCount);
        _plantMachine?.Update(time, tickCount);
        _shippingMachine?.Update(time, tickCount);
        _purchaseMachine?.Update(time, tickCount);
        _nativeActionMachine?.Update(time, tickCount);
        _navigationMachine.Update(time, tickCount);
        if (_actor is FarmerMechanicsActor nativeActor && !Rest.Paused && !Game1.paused && !Game1.eventUp &&
            !StardewAI.Companion.Mod.Menus.CompanionMenuClock.HasBlockingMenu)
        {
            nativeActor.UpdateMovementAnimation(time);
            if (nativeActor.GameFarmer?.currentLocation is { } location
                && !ReferenceEquals(location, Game1.currentLocation) && !location.farmers.Any())
            {
                // Empty locations don't receive native visual terrain ticks.
                // Finish real falling trees so native drops and stump state settle.
                foreach (var pair in location.terrainFeatures.Pairs.ToArray())
                    if (pair.Value is StardewValley.TerrainFeatures.Tree tree && tree.falling.Value
                        && tree.tickUpdate(time))
                        location.terrainFeatures.Remove(pair.Key);
            }
            if (tickCount % 6 == 0 && CompanionDebrisPickup.CollectNearby(nativeActor.GameFarmer))
                OnInventoryChanged?.Invoke();
        }
    }

    /// <summary>
    /// Core entry point to start a water-zone task on the actor and state machine.
    /// Shared by both WebSocket skill.execute and SMAPI console ai_water commands.
    /// </summary>
    public bool TryStartWaterZone(
        WaterZoneRequest request,
        EnvelopeDto? envelope,
        out WaterZoneResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            // 0. Check cancellation tombstone (cancellation-before-action)
            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            // 1. Enforce one active task invariant
            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            // 2. Start tick-driven state machine
            if (!_stateMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"water-zone rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"water-zone accepted (commandId={request.CommandId}, taskId={request.TaskId}, tiles={request.TargetTiles.Count}).");
            rejectReason = null;
            return true;
        }
    }

    /// <summary>
    /// Core entry point to start a harvest-zone task.
    /// </summary>
    public bool TryStartHarvestZone(
        HarvestZoneRequest request,
        EnvelopeDto? envelope,
        out HarvestZoneResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_harvestMachine is null)
            {
                rejectReason = "Harvest skill is not available (no harvest adapter configured).";
                earlyResult = null;
                return false;
            }

            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_harvestMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"harvest-zone rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"harvest-zone accepted (commandId={request.CommandId}, taskId={request.TaskId}, tiles={request.TargetTiles.Count}).");
            rejectReason = null;
            return true;
        }
    }

    /// <summary>
    /// Core entry point to start a deposit-chest or organize-chest task.
    /// </summary>
    public bool TryStartChestAction(
        ChestActionRequest request,
        EnvelopeDto? envelope,
        out ChestActionResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_chestMachine is null)
            {
                rejectReason = "Chest skills are not available (no chest adapter configured).";
                earlyResult = null;
                return false;
            }

            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_chestMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"{request.SkillId} rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"{request.SkillId} accepted (commandId={request.CommandId}, taskId={request.TaskId}, chest=({request.ChestTile.X},{request.ChestTile.Y})).");
            rejectReason = null;
            return true;
        }
    }

    /// <summary>
    /// Core entry point to start a hoe-tiles task.
    /// </summary>
    public bool TryStartHoeZone(
        HoeZoneRequest request,
        EnvelopeDto? envelope,
        out HoeZoneResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_hoeMachine is null)
            {
                rejectReason = "Hoe skill is not available (no hoe adapter configured).";
                earlyResult = null;
                return false;
            }

            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_hoeMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"hoe-tiles rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"hoe-tiles accepted (commandId={request.CommandId}, taskId={request.TaskId}, tiles={request.TargetTiles.Count}).");
            rejectReason = null;
            return true;
        }
    }

    /// <summary>
    /// Core entry point to start a plant-seeds task.
    /// </summary>
    public bool TryStartPlantZone(
        PlantZoneRequest request,
        EnvelopeDto? envelope,
        out PlantZoneResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_plantMachine is null)
            {
                rejectReason = "Plant skill is not available (no plant adapter configured).";
                earlyResult = null;
                return false;
            }

            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_plantMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"plant-seeds rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"plant-seeds accepted (commandId={request.CommandId}, taskId={request.TaskId}, seed={request.SeedItemId}, tiles={request.TargetTiles.Count}).");
            rejectReason = null;
            return true;
        }
    }

    public bool TryStartShipping(
        ShippingRequest request,
        EnvelopeDto? envelope,
        out ShippingResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = $"Task '{request.TaskId}' was cancelled before execution started.";
                earlyResult = null;
                return false;
            }

            if (_shippingMachine is null)
            {
                rejectReason = "Shipping skill is not available (no shipping adapter configured).";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_shippingMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"ship-items rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"ship-items accepted (commandId={request.CommandId}, taskId={request.TaskId}, items={request.Items.Count}).");
            rejectReason = null;
            return true;
        }
    }

    public bool TryStartPurchase(
        PurchaseRequest request,
        EnvelopeDto? envelope,
        out PurchaseResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = $"Task '{request.TaskId}' was cancelled before execution started.";
                earlyResult = null;
                return false;
            }

            if (_purchaseMachine is null)
            {
                rejectReason = "Purchase skill is not available (no purchase adapter configured).";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_purchaseMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"purchase-items rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"purchase-items accepted (commandId={request.CommandId}, taskId={request.TaskId}, items={request.Items.Count}, budget={request.BudgetLimit}).");
            rejectReason = null;
            return true;
        }
    }

    public bool TryStartNavigation(
        NavigationRequest request,
        EnvelopeDto? envelope,
        out NavigationResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = $"Task '{request.TaskId}' was cancelled before execution started.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_navigationMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"navigate-to rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"navigate-to accepted (commandId={request.CommandId}, taskId={request.TaskId}, target={request.LocationId}:{request.TargetTile}).");
            rejectReason = null;
            return true;
        }
    }

    private bool TryCheckIdle(out string? rejectReason)
    {
        if (_fishingMachine?.IsExecuting == true) { rejectReason="Native player is fishing."; return false; }
        if (_combatMachine?.IsExecuting == true) { rejectReason="Native player is using a weapon."; return false; }
        if (_eatingMachine?.IsExecuting == true) { rejectReason="Native player is eating."; return false; }
        if (_actor is PlayerActor nativeActor && nativeActor.GameFarmer is { } nativeFarmer
            && nativeFarmer.isEating)
        { rejectReason="Native player eating is still settling."; return false; }
        if (_chestObservation?.IsExecuting == true) { rejectReason="Actor is opening a native chest."; return false; }
        if (_actor is PlayerActor player && (!player.BindingValid || PlayerAuthority?.AgentOwns != true))
        {
            rejectReason = "PLAYER_AUTHORITY_REQUIRED: a valid native-player binding and agent ownership are required.";
            return false;
        }
        if (_sleepMachine?.IsExecuting == true)
        {
            rejectReason = "Actor is busy completing native sleep and save.";
            return false;
        }
        if (Rest.IsResting && Rest.IsDaytimeRest && _restRequest == null && _actor.Stamina > 0)
            Rest.Wake();
        if (Rest.IsResting)
        {
            rejectReason = Rest.IsDaytimeRest
                ? "LOW_STAMINA_REST: companion is recovering in bed; resume unfinished work when awake."
                : "BEDTIME: companion is resting; resume unfinished work tomorrow.";
            return false;
        }
        if (_actor.ActiveTaskId is not null || _stateMachine.IsExecuting ||
            _harvestMachine?.IsExecuting == true || _chestMachine?.IsExecuting == true ||
            _hoeMachine?.IsExecuting == true || _plantMachine?.IsExecuting == true ||
            _shippingMachine?.IsExecuting == true || _purchaseMachine?.IsExecuting == true ||
            _nativeActionMachine?.IsExecuting == true ||
            _navigationMachine.IsExecuting)
        {
            rejectReason = $"Actor is busy executing active task '{_actor.ActiveTaskId ?? ActiveMachine?.ActiveTaskId}'.";
            return false;
        }

        rejectReason = null;
        return true;
    }

    public bool TryAcceptSkillExecute(
        SkillExecutePayload payload,
        EnvelopeDto envelope,
        out SkillResultPayload? rejectResult)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(envelope);

        lock (_taskLock)
        {
            string skillId = payload.SkillId ?? "";
            if (ConnectionActionsAllowed?.Invoke() == false && !skillId.StartsWith("inspect-"))
            {
                rejectResult = BuildRejection(payload, "CONNECTION_SWITCH_PENDING", "Conversation source handoff is not confirmed; no new action is allowed.", true);
                return false;
            }
            if (PresetBusinessAllowed is not null && !skillId.StartsWith("inspect-") && !PresetBusinessAllowed())
            {
                rejectResult = BuildRejection(payload, "PRESET_DAY_LIMIT", "Independent preset day budget ended; only observation/reporting is allowed. NewRun starts a fresh budget.", false);
                return false;
            }
            if (_actor is PlayerActor binding && !binding.BindingValid) {
                rejectResult=BuildRejection(payload,"ACTOR_BINDING_LOST","Native player binding changed; no substitute actor is allowed.",false); return false;
            }
            if (ActorGuards.IsPlayerBound(_actor) && !skillId.StartsWith("inspect-") && PlayerAuthority?.AgentOwns != true) {
                rejectResult = BuildRejection(payload, "PLAYER_CONTROL_NOT_HELD", "Agent does not hold player control.", false); return false;
            }
            if (skillId == "rest")
            {
                if (ActorGuards.IsPlayerBound(_actor) || payload.Parameters.TargetStamina is not float target
                    || !float.IsFinite(target) || target <= 0 || target > _actor.MaxStamina)
                { rejectResult = BuildRejection(payload, "INVALID_REST_TARGET", "Companion rest requires targetStamina above zero and no higher than maximum stamina.", false); return false; }
                if (_restRequest != null || ActiveMachine != null || (Rest.IsResting && !Rest.IsDaytimeRest))
                { rejectResult = BuildRejection(payload, "ACTOR_BUSY", "Finish or cancel current work before resting.", true); return false; }
                Rest.BeginDaytimeRest(target);
                _restRequest = payload;
                _restEnvelope = envelope;
                _currentExecuteCommandId = payload.CommandId;
                rejectResult = null;
                return true;
            }
            if (skillId is "native-advance" or "native-answer") {
                if (!TryCheckIdle(out var busy)) { rejectResult=BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                if (skillId == "native-advance") return TryAcceptNativeAdvance(payload,envelope,out rejectResult);
                if (payload.Parameters.ChoiceIndex is not int) {
                    rejectResult=BuildRejection(payload,"CHOICE_REQUIRED","Explicit choiceIndex is required; no default choice is made.",false); return false;
                }
                return TryAcceptNativeAnswer(payload,envelope,out rejectResult);
            }
            if (skillId=="native-menu-select") return TryAcceptPlayerInteraction(payload,envelope,out rejectResult);
            if (ActorGuards.IsPlayerBound(_actor) && !skillId.StartsWith("inspect-")
                && !(skillId == "sleep" && _sleepMachine?.CanResumeOwnedOvernight == true)
                && TryDescribeNativeUiBlock(out var uiCode,out var uiMessage, skillId is "navigate-to" or "talk-npc" or "interact-tile" or "open-shop" or "purchase-items",
                    allowedShopId: skillId == "purchase-items" ? payload.Parameters.ShopId : null)) {
                rejectResult=BuildRejection(payload,uiCode,uiMessage,true,NativeUiDetails()); return false;
            }
            if (skillId is "discover-extension-api" or "list-extensions" or "load-extension" or "invoke-extension") return TryAcceptExtension(payload,envelope,out rejectResult);
            if (skillId is "talk-npc" or "interact-tile" or "fish" or "attack")
                return TryAcceptPlayerInteraction(payload,envelope,out rejectResult);
            if (skillId == "eat-food" && _actor is PlayerActor eatingPlayer)
            {
                if (!TryCheckIdle(out var busy)) { rejectResult=BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                if (_cancelledTaskIds.Contains(payload.TaskId) || _cancelledTaskIds.Contains(payload.CommandId))
                { rejectResult=BuildRejection(payload,"CANCELLED","This food command was cancelled before execution.",false); return false; }
                if (_eatingMachine is null)
                {
                    _eatingMachine = new(eatingPlayer, () => PlayerAuthority?.AgentOwns == true, () => _observer.WorldRevision);
                    _eatingMachine.Completed += CompleteExecution;
                }
                _currentExecuteEnvelope = envelope;
                _currentExecuteCommandId = payload.CommandId;
                return _eatingMachine.Start(payload, out rejectResult);
            }
            if (skillId == "open-shop" && _actor is PlayerActor shopPlayer) {
                if (!TryCheckIdle(out var busy)) { rejectResult=BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                StardewValley.Menus.ShopMenu? opened=null;
                try {
                    var shopId=payload.Parameters.ShopId ?? throw new ArgumentException("Shop ID is required.");
                    var metadata=_observer.GetShopActionMetadata(shopId,payload.Parameters.LocationId);
                    if (metadata.LocationName != shopPlayer.LocationName || !_observer.GetShopCounterTiles(shopId,shopPlayer.LocationName).Any(t=>shopPlayer.Tile.IsAdjacentTo(t) || shopPlayer.Tile==t))
                        throw new InvalidOperationException("Navigate to the requested shop counter on the same map first.");
                    if (Game1.activeClickableMenu != null) throw new InvalidOperationException("An existing native menu is open.");
                    shopPlayer.Halt();
                    if (!StardewAI.Companion.Mod.PlayerMode.NativeShopInteraction.TryOpen(_observer,shopPlayer,shopId,out opened,out var openError))
                        throw new InvalidOperationException(openError);
                    var result=new SkillResultPayload(payload.CommandId,payload.TaskId,"succeeded",1,0,0,_observer.WorldRevision,new(),SkillId:skillId,
                        Details:new Dictionary<string,object>{["shop"]=InspectShop(shopId),["observationScope"]="native-menu-at-counter"});
                    _lastSkillResultPayload=result;
                    if (_transportServer != null) _ = _transportServer.SendSkillResultAsync(result,envelope.MessageId,envelope.IdempotencyKey);
                    rejectResult=null; return true;
                } catch (Exception ex) { rejectResult=BuildRejection(payload,"SHOP_OPEN_UNAVAILABLE",ex.Message,false);return false; }
                finally { if (opened != null && ReferenceEquals(Game1.activeClickableMenu,opened)) opened.exitThisMenu(); }
            }
            if (skillId == "open-chest" && _actor is PlayerActor nativePlayer && _observer is StardewAI.Companion.Mod.PlayerMode.PlayerKnownObserver knownObserver) {
                if (!TryCheckIdle(out var busy)) { rejectResult=BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                if (_chestObservation == null) { _chestObservation=new(nativePlayer,knownObserver); _chestObservation.Completed += CompleteExecution; }
                _currentExecuteEnvelope=envelope; _currentExecuteCommandId=payload.CommandId;
                _chestObservation.Start(payload); rejectResult=null; return true;
            }
            if (skillId == "wait") {
                if (!TryCheckIdle(out var busy)) { rejectResult = BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                if (_waitMachine is null) {
                    _waitMachine = new(_actor, _observer, () => {
                        if (_actor is PlayerActor player && (!player.BindingValid || PlayerAuthority?.AgentOwns != true))
                            return "Native player binding or agent control ended.";
                        return TryDescribeNativeUiBlock(out _, out var message) ? message : null;
                    });
                    _waitMachine.Completed += CompleteExecution;
                }
                _currentExecuteEnvelope = envelope; _currentExecuteCommandId = payload.CommandId;
                return _waitMachine.Start(payload, out rejectResult);
            }
            if (skillId == "sleep" && ActorGuards.IsPlayerBound(_actor)) {
                if (!TryCheckIdle(out var busy)) { rejectResult = BuildRejection(payload,"ACTOR_BUSY",busy!,true); return false; }
                _sleepMachine ??= new PlayerSleepStateMachine(_actor,_observer,new NavigationStateMachine(_actor,_observer,_navigator,_mapGraph,null,_log),log: _log);
                if (!_sleepCompletionBound) { _sleepMachine.OnCompleted += r => CompleteExecution(r.ToTransportPayload() with { SkillId = _sleepSkillId }); _sleepCompletionBound=true; }
                _currentExecuteEnvelope=envelope; _currentExecuteCommandId=payload.CommandId;
                _sleepSkillId = "sleep";
                var started = _sleepMachine.Start(new PlayerSleepRequest(payload.CommandId,payload.TaskId,envelope.IdempotencyKey,payload.ExpectedWorldRevision,payload.Budgets.MaxGameMinutes,payload.CancelPolicy),out var error);
                rejectResult = error?.ToTransportPayload(); return started;
            }

            bool isWater = string.Equals(skillId, "water-zone", StringComparison.OrdinalIgnoreCase);
            bool isHarvest = string.Equals(skillId, "harvest-zone", StringComparison.OrdinalIgnoreCase);
            bool isDeposit = string.Equals(skillId, "deposit-chest", StringComparison.OrdinalIgnoreCase);
            bool isOrganize = string.Equals(skillId, "organize-chest", StringComparison.OrdinalIgnoreCase);
            bool isWithdraw = string.Equals(skillId, "withdraw-chest", StringComparison.OrdinalIgnoreCase);
            bool isHoe = string.Equals(skillId, "hoe-tiles", StringComparison.OrdinalIgnoreCase);
            bool isPlant = string.Equals(skillId, "plant-seeds", StringComparison.OrdinalIgnoreCase);
            bool isShip = string.Equals(skillId, "ship-items", StringComparison.OrdinalIgnoreCase);
            bool isNavigate = string.Equals(skillId, "navigate-to", StringComparison.OrdinalIgnoreCase);
            bool isPurchase = string.Equals(skillId, "purchase-items", StringComparison.OrdinalIgnoreCase);

            NativeActionKind? nativeKind = skillId.ToLowerInvariant() switch
            {
                "refill-watering-can" => NativeActionKind.RefillWateringCan,
                "apply-fertilizer" => NativeActionKind.ApplyFertilizer,
                "clear-debris" => NativeActionKind.ClearDebris,
                "pickup-items" => NativeActionKind.PickupItems,
                "insert-machine" => NativeActionKind.InsertMachine,
                "collect-machine" => NativeActionKind.CollectMachine,
                "pet-animal" => NativeActionKind.PetAnimal,
                "feed-animals" => NativeActionKind.FeedAnimals,
                "toggle-animal-door" => NativeActionKind.ToggleAnimalDoor,
                "collect-animal-produce" => NativeActionKind.CollectAnimalProduce,
                "chop-tree" => NativeActionKind.ChopTree,
                "place-items" => NativeActionKind.PlaceItems,
                "rotate-furniture" => NativeActionKind.RotateFurniture,
                "remove-items" => NativeActionKind.RemoveItems,
                "craft-items" => NativeActionKind.CraftItems,
                "cut-grass" => NativeActionKind.CutGrass,
                "eat-food" => NativeActionKind.EatFood,
                "build-building" => NativeActionKind.BuildBuilding,
                "upgrade-building" => NativeActionKind.UpgradeBuilding,
                "purchase-animal" => NativeActionKind.PurchaseAnimal,
                "move-building" => NativeActionKind.MoveBuilding,
                _ => null
            };
            if (ActorGuards.IsPlayerBound(_actor) && nativeKind.HasValue && nativeKind.Value is not
                (NativeActionKind.RefillWateringCan or NativeActionKind.ClearDebris or NativeActionKind.CutGrass or NativeActionKind.ChopTree or NativeActionKind.ApplyFertilizer or NativeActionKind.PickupItems or NativeActionKind.CraftItems or NativeActionKind.PlaceItems or NativeActionKind.RotateFurniture or NativeActionKind.RemoveItems
                 or NativeActionKind.BuildBuilding or NativeActionKind.PurchaseAnimal or NativeActionKind.FeedAnimals
                 or NativeActionKind.PetAnimal or NativeActionKind.ToggleAnimalDoor
                 or NativeActionKind.InsertMachine or NativeActionKind.CollectMachine))
            {
                rejectResult=BuildRejection(payload,"PLAYER_ACTION_UNSUPPORTED","This action has not been enabled in the native player farming phase.",false);
                return false;
            }

            if (skillId is "inspect-player-activities" or "inspect-location" or "inspect-map-image" or "inspect-crafting" or "inspect-machines" or "inspect-production" or "inspect-building-services" or "inspect-planting" or "inspect-route" or "inspect-livestock" or "inspect-shop")
            {
                try
                {
                    object space = skillId == "inspect-player-activities" ? InspectPlayerActivities() : skillId == "inspect-location"
                        ? _observer.InspectLocation(payload.Parameters.LocationId, payload.Parameters.Region is { } region ? new Rectangle(region.X, region.Y, region.Width, region.Height) : null, payload.Parameters.OverviewOnly)
                        : skillId == "inspect-livestock" ? InspectLivestock(payload.Parameters.LocationId)
                        : skillId == "inspect-shop" ? InspectShop(payload.Parameters.ShopId ?? throw new ArgumentException("Shop ID is required."))
                        : skillId == "inspect-route" ? _navigationMachine.PreviewRoute(payload.Parameters.LocationId,
                            payload.Parameters.Tile is { } routeTile ? new TileCoordinate(routeTile.X, routeTile.Y) : throw new ArgumentException("Route destination tile is required."))
                        : skillId == "inspect-planting" ? _observer.InspectPlanting(payload.Parameters.LocationId, _actor, payload.Parameters.Region is { } plot ? new Rectangle(plot.X, plot.Y, plot.Width, plot.Height) : null)
                        : skillId == "inspect-building-services" ? NormalNativeActionAdapter.InspectBuildingServices(payload.Parameters.LocationId)
                        : skillId == "inspect-machines" ? InspectMachinesWithAccess(payload.Parameters.LocationId)
                        : skillId == "inspect-production" ? _observer.InspectProduction(payload.Parameters.LocationId, _actor)
                        : skillId == "inspect-crafting" ? (payload.Parameters.RequiredQuantity.HasValue
                            || payload.Parameters.RecipeName != null || payload.Parameters.ItemId != null || payload.Parameters.BuildingType != null
                            ? FarmMaterialEstimate.Capture(_actor, payload.Parameters) : _observer.InspectCrafting(_actor))
                        : _observer.InspectMapImage(payload.Parameters.LocationId, payload.Parameters.Region is { } imageRegion ? new Rectangle(imageRegion.X, imageRegion.Y, imageRegion.Width, imageRegion.Height) : null);
                    var result = new SkillResultPayload(payload.CommandId, payload.TaskId, "succeeded", 0, 0, 0,
                        _observer.WorldRevision, new(), new SkillResultResources(0, 0, 0), SkillId: skillId,
                        Details: new Dictionary<string, object> { [skillId == "inspect-player-activities" ? "activities" : skillId == "inspect-shop" ? "shop" : skillId == "inspect-livestock" ? "livestock" : skillId == "inspect-route" ? "route" : skillId == "inspect-location" ? "farmSpace" : skillId == "inspect-planting" ? "planting" : skillId == "inspect-crafting" ? "crafting" : skillId == "inspect-building-services" ? "buildingServices" : skillId == "inspect-machines" ? "machines" : skillId == "inspect-production" ? "production" : "mapImage"] = space });
                    _lastSkillResultPayload = result;
                    if (_transportServer is not null)
                        _ = _transportServer.SendSkillResultAsync(result, envelope.MessageId, envelope.IdempotencyKey);
                    rejectResult = null;
                    return true;
                }
                catch (Exception ex)
                {
                    rejectResult = BuildRejection(payload, "SPATIAL_OBSERVATION_UNAVAILABLE", ex.Message, retryable: false);
                    return false;
                }
            }

            // 1. Validate skill identifier
            if (!isWater && !isHarvest && !isDeposit && !isOrganize && !isWithdraw && !isHoe && !isPlant && !isShip && !isNavigate && !isPurchase && nativeKind is null)
            {
                rejectResult = BuildRejection(payload, "UNSUPPORTED_SKILL",
                    $"Skill '{payload.SkillId}' is not supported.", retryable: false);
                return false;
            }

            // 2. Parameter shape validation (defense-in-depth; transport validates first)
            if (payload.Parameters is null || string.IsNullOrWhiteSpace(payload.Parameters.LocationId))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.locationId is required.", retryable: false);
                return false;
            }

            if (isNavigate && payload.Parameters.Tile is null)
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.tile is required for navigate-to.", retryable: false);
                return false;
            }

            if (isPurchase && (payload.Parameters.Items is null || payload.Parameters.Items.Count == 0))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.items is required and must not be empty for purchase-items.", retryable: false);
                return false;
            }

            if (isPurchase && (payload.Parameters.EffectiveBudgetLimit is null || payload.Parameters.EffectiveBudgetLimit.Value <= 0))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.budget_limit is required and must be a positive integer.", retryable: false);
                return false;
            }

            if ((isWater || isHarvest || isHoe || isPlant) && (payload.Parameters.Tiles is null || payload.Parameters.Tiles.Count == 0))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.tiles must contain at least one tile.", retryable: false);
                return false;
            }

            if (isPlant && string.IsNullOrWhiteSpace(payload.Parameters.SeedItemId))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.seedItemId is required for plant-seeds.", retryable: false);
                return false;
            }

            if ((isDeposit || isOrganize) && payload.Parameters.ChestTile is null)
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.chestTile is required for chest skills.", retryable: false);
                return false;
            }

            if (isDeposit && payload.Parameters.Items is not null &&
                (payload.Parameters.ItemIds is not null || payload.Parameters.Items.Count == 0 ||
                 payload.Parameters.Items.Any(i => string.IsNullOrWhiteSpace(i.ItemId) || i.Count < 1)))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                    "Deposit requires either itemIds or non-empty items with positive counts.", retryable: false);
                return false;
            }

            if (isShip && (payload.Parameters.Items is null || payload.Parameters.Items.Count == 0))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.items must contain at least one item.", retryable: false);
                return false;
            }

            if (isShip && payload.Parameters.Items!.Any(i => string.IsNullOrWhiteSpace(i.ItemId) || i.Count < 1))
            {
                rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "parameters.items entries must specify a non-empty itemId and count >= 1.", retryable: false);
                return false;
            }

            if (nativeKind is not null)
            {
                if (nativeKind is NativeActionKind.PlaceItems or NativeActionKind.RotateFurniture or NativeActionKind.RemoveItems &&
                    (string.IsNullOrWhiteSpace(payload.Parameters.ItemId) || payload.Parameters.Tiles is not { Count: > 0 and <= 64 }))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "Construction requires itemId and 1-64 explicit tiles.", retryable: false);
                    return false;
                }
                if (nativeKind is NativeActionKind.BuildBuilding or NativeActionKind.UpgradeBuilding or NativeActionKind.PurchaseAnimal &&
                    (payload.Parameters.EffectiveBudgetLimit is not > 0
                     || nativeKind == NativeActionKind.BuildBuilding && (payload.Parameters.Tile is null || string.IsNullOrWhiteSpace(payload.Parameters.BuildingType))
                     || nativeKind == NativeActionKind.UpgradeBuilding && (string.IsNullOrWhiteSpace(payload.Parameters.BuildingName)||string.IsNullOrWhiteSpace(payload.Parameters.BuildingType))
                     || nativeKind == NativeActionKind.PurchaseAnimal && (string.IsNullOrWhiteSpace(payload.Parameters.BuildingName)||string.IsNullOrWhiteSpace(payload.Parameters.AnimalType)||string.IsNullOrWhiteSpace(payload.Parameters.AnimalName) && string.IsNullOrWhiteSpace(payload.Parameters.AnimalId))))
                {
                    rejectResult=BuildRejection(payload,"INVALID_PARAMETERS","Building services require a positive budget limit and explicit service targets.",retryable:false);
                    return false;
                }
                if (nativeKind == NativeActionKind.EatFood && (string.IsNullOrWhiteSpace(payload.Parameters.ItemId) || (payload.Parameters.ItemCount ?? 1) != 1))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "Eating requires itemId and exactly one food item.", retryable: false);
                    return false;
                }
                if (nativeKind == NativeActionKind.CraftItems &&
                    (string.IsNullOrWhiteSpace(payload.Parameters.RecipeName) || (payload.Parameters.ItemCount ?? 1) is < 1 or > 64))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "Crafting requires recipeName and itemCount 1-64 (craft iterations).", retryable: false);
                    return false;
                }
                if (nativeKind == NativeActionKind.MoveBuilding &&
                    (payload.Parameters.Tile is null || string.IsNullOrWhiteSpace(payload.Parameters.BuildingName)))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS", "Building relocation requires buildingName (observed id) and tile.", retryable: false);
                    return false;
                }
                bool needsTiles = nativeKind is NativeActionKind.RefillWateringCan
                    or NativeActionKind.ApplyFertilizer or NativeActionKind.ClearDebris
                    or NativeActionKind.PickupItems or NativeActionKind.CollectMachine
                    or NativeActionKind.PetAnimal or NativeActionKind.CollectAnimalProduce
                    or NativeActionKind.ToggleAnimalDoor or NativeActionKind.ChopTree
                    or NativeActionKind.PlaceItems or NativeActionKind.RotateFurniture or NativeActionKind.RemoveItems or NativeActionKind.CutGrass;

                if (needsTiles && (payload.Parameters.Tiles is null || payload.Parameters.Tiles.Count == 0))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                        $"parameters.tiles must contain at least one tile for {payload.SkillId}.", retryable: false);
                    return false;
                }

                if (nativeKind == NativeActionKind.ApplyFertilizer && string.IsNullOrWhiteSpace(payload.Parameters.FertilizerItemId))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                        "parameters.fertilizerItemId is required for apply-fertilizer.", retryable: false);
                    return false;
                }

                if (nativeKind == NativeActionKind.InsertMachine &&
                    (payload.Parameters.Tile is null || string.IsNullOrWhiteSpace(payload.Parameters.ItemId)))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                        "parameters.tile and parameters.itemId are required for insert-machine.", retryable: false);
                    return false;
                }

                if (nativeKind is NativeActionKind.PetAnimal or NativeActionKind.CollectAnimalProduce &&
                    string.IsNullOrWhiteSpace(payload.Parameters.AnimalName) && string.IsNullOrWhiteSpace(payload.Parameters.AnimalId))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                        $"parameters.animalName is required for {payload.SkillId}.", retryable: false);
                    return false;
                }

                if (nativeKind == NativeActionKind.FeedAnimals && string.IsNullOrWhiteSpace(payload.Parameters.BuildingName))
                {
                    rejectResult = BuildRejection(payload, "INVALID_PARAMETERS",
                        "parameters.buildingName (the animal building interior name) is required for feed-animals.", retryable: false);
                    return false;
                }
            }

            // 3. Dispatch to the matching execution path
            bool accepted;
            SkillResultPayload? earlyPayload = null;
            string? rejectReason = null;

            if (isWater)
            {
                var tileCoords = payload.Parameters.Tiles!
                    .Select(t => new TileCoordinate(t.X, t.Y))
                    .ToList();

                var request = new WaterZoneRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    TargetTiles: tileCoords,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision,
                    IncludeEmptyTiles: payload.Parameters.IncludeEmptyTiles
                );

                accepted = TryStartWaterZone(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isHarvest)
            {
                var tileCoords = payload.Parameters.Tiles!
                    .Select(t => new TileCoordinate(t.X, t.Y))
                    .ToList();

                var request = new HarvestZoneRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    TargetTiles: tileCoords,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartHarvestZone(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isHoe)
            {
                var tileCoords = payload.Parameters.Tiles!
                    .Select(t => new TileCoordinate(t.X, t.Y))
                    .ToList();

                var request = new HoeZoneRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    TargetTiles: tileCoords,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartHoeZone(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isPlant)
            {
                var tileCoords = payload.Parameters.Tiles!
                    .Select(t => new TileCoordinate(t.X, t.Y))
                    .ToList();

                var request = new PlantZoneRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    SeedItemId: payload.Parameters.SeedItemId!,
                    TargetTiles: tileCoords,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartPlantZone(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isShip)
            {
                var request = new ShippingRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    Items: payload.Parameters.Items!,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartShipping(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isNavigate)
            {
                var targetTile = payload.Parameters.Tile!;
                var request = new NavigationRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: payload.Parameters.LocationId,
                    TargetTile: new TileCoordinate(targetTile.X, targetTile.Y),
                    MaxGameMinutes: payload.Budgets?.MaxGameMinutes ?? 0,
                    MaxStamina: payload.Budgets?.MaxStamina > 0 ? payload.Budgets.MaxStamina : 50f,
                    MaxWater: payload.Budgets?.MaxWater ?? 0,
                    CancelPolicy: payload.CancelPolicy ?? "safe-point"
                );

                accepted = TryStartNavigation(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isPurchase)
            {
                int budgetLimit = payload.Parameters.EffectiveBudgetLimit ?? 0;
                string shopId = !string.IsNullOrWhiteSpace(payload.Parameters.ShopId) ? payload.Parameters.ShopId : "SeedShop";
                var items = payload.Parameters.Items?.Select(i => new PurchaseItemRequest(i.ItemId, i.Count)).ToList()
                    ?? new List<PurchaseItemRequest>();

                var request = new PurchaseRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    ShopId: shopId,
                    LocationId: payload.Parameters.LocationId,
                    Items: items,
                    BudgetLimit: budgetLimit,
                    MaxStamina: payload.Budgets?.MaxStamina > 0 ? payload.Budgets.MaxStamina : 50f,
                    MaxWater: payload.Budgets?.MaxWater ?? 0,
                    MaxGameMinutes: payload.Budgets?.MaxGameMinutes ?? 0,
                    CancelPolicy: payload.CancelPolicy ?? "safe-point",
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartPurchase(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (nativeKind is not null)
            {
                var targets = new List<NativeActionTarget>();
                if (nativeKind == NativeActionKind.MoveBuilding)
                {
                    var destination = payload.Parameters.Tile!;
                    targets.Add(new NativeActionTarget(new TileCoordinate(destination.X, destination.Y), payload.Parameters.BuildingName));
                }
                else if (nativeKind is NativeActionKind.BuildBuilding or NativeActionKind.UpgradeBuilding or NativeActionKind.PurchaseAnimal)
                { targets.Add(new NativeActionTarget(_actor.Tile,payload.Parameters.BuildingName)); }
                else if (nativeKind is NativeActionKind.CraftItems or NativeActionKind.EatFood)
                {
                    for (int i = 0; i < (payload.Parameters.ItemCount ?? 1); i++) targets.Add(new NativeActionTarget(_actor.Tile));
                }
                else if (payload.Parameters.Tiles is { Count: > 0 })
                {
                    foreach (var tile in payload.Parameters.Tiles)
                        targets.Add(new NativeActionTarget(new TileCoordinate(tile.X, tile.Y), payload.Parameters.AnimalId is { Length: > 0 } id ? "id:"+id : payload.Parameters.AnimalName));
                }
                else if (payload.Parameters.Tile is { } single)
                {
                    targets.Add(new NativeActionTarget(new TileCoordinate(single.X, single.Y), payload.Parameters.BuildingName));
                }
                else if (nativeKind == NativeActionKind.FeedAnimals)
                {
                    targets.Add(new NativeActionTarget(_actor.Tile, payload.Parameters.BuildingName));
                }

                string nativeLocation = nativeKind == NativeActionKind.FeedAnimals &&
                    !string.IsNullOrWhiteSpace(payload.Parameters.BuildingName)
                    ? payload.Parameters.BuildingName!
                    : payload.Parameters.LocationId;

                var request = new NativeActionRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    LocationId: nativeLocation,
                    Kind: nativeKind.Value,
                    SkillId: skillId,
                    Targets: targets,
                    ItemId: nativeKind == NativeActionKind.ApplyFertilizer
                        ? payload.Parameters.FertilizerItemId
                        : nativeKind == NativeActionKind.CraftItems ? payload.Parameters.RecipeName : payload.Parameters.ItemId,
                    InventorySlot: payload.Parameters.InventorySlot,
                    ItemCount: payload.Parameters.ItemCount ?? 1,
                    MaxStamina: payload.Budgets?.MaxStamina > 0 ? payload.Budgets.MaxStamina : 50f,
                    MaxWater: payload.Budgets?.MaxWater ?? 0,
                    MaxGameMinutes: payload.Budgets?.MaxGameMinutes ?? 0,
                    CancelPolicy: payload.CancelPolicy ?? "safe-point",
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision,
                    BuildingType: payload.Parameters.BuildingType,
                    BuildingId: payload.Parameters.BuildingName,
                    AnimalType: payload.Parameters.AnimalType,
                    AnimalName: payload.Parameters.AnimalName,
                    BudgetLimit: payload.Parameters.EffectiveBudgetLimit,
                    DestinationTile: payload.Parameters.Tile is { } dest ? new TileCoordinate(dest.X,dest.Y) : null
                );

                accepted = TryStartNativeAction(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else if (isWithdraw)
            {
                var chestTile = payload.Parameters.ChestTile!;
                var withdrawSpecs = new List<WithdrawItemSpec>();
                if (payload.Parameters.Items is { Count: > 0 })
                {
                    foreach (var it in payload.Parameters.Items)
                    {
                        if (!string.IsNullOrWhiteSpace(it.ItemId) && it.Count > 0)
                        {
                            withdrawSpecs.Add(new WithdrawItemSpec(it.ItemId, it.Count));
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(payload.Parameters.SeedItemId))
                {
                    withdrawSpecs.Add(new WithdrawItemSpec(payload.Parameters.SeedItemId, 1));
                }

                var request = new ChestActionRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    Kind: ChestActionKind.Withdraw,
                    LocationId: payload.Parameters.LocationId,
                    ChestTile: new TileCoordinate(chestTile.X, chestTile.Y),
                    WithdrawItems: withdrawSpecs,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartChestAction(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }
            else
            {
                var chestTile = payload.Parameters.ChestTile!;
                var request = new ChestActionRequest(
                    CommandId: payload.CommandId,
                    TaskId: payload.TaskId,
                    Kind: isDeposit ? ChestActionKind.Deposit : ChestActionKind.Organize,
                    LocationId: payload.Parameters.LocationId,
                    ChestTile: new TileCoordinate(chestTile.X, chestTile.Y),
                    ItemIds: isDeposit ? payload.Parameters.ItemIds : null,
                    DepositItems: isDeposit ? payload.Parameters.Items?.Select(i => new DepositItemSpec(i.ItemId, i.Count)).ToList() : null,
                    MaxStamina: payload.Budgets.MaxStamina,
                    MaxWater: payload.Budgets.MaxWater,
                    MaxGameMinutes: payload.Budgets.MaxGameMinutes,
                    CancelPolicy: payload.CancelPolicy,
                    IdempotencyKey: envelope.IdempotencyKey,
                    ExpectedWorldRevision: payload.ExpectedWorldRevision
                );

                accepted = TryStartChestAction(request, envelope, out var earlyResult, out rejectReason);
                earlyPayload = earlyResult?.ToTransportPayload();
            }

            if (!accepted)
            {
                if (_cancelledTaskIds.Contains(payload.TaskId) || _cancelledTaskIds.Contains(payload.CommandId))
                {
                    rejectResult = new SkillResultPayload(
                        CommandId: payload.CommandId,
                        TaskId: payload.TaskId,
                        TerminalState: "cancelled",
                        CompletedCount: 0,
                        SkippedCount: 0,
                        FailedCount: 0,
                        FinalWorldRevision: _observer.WorldRevision,
                        Effects: new List<Dictionary<string, object>>(),
                        Error: new SkillResultError("CANCELLED_BEFORE_EXECUTE", "Task was cancelled prior to execution.", null, false),
                        SkillId: payload.SkillId
                    );
                    return false;
                }

                if (_actor.ActiveTaskId is not null)
                {
                    rejectResult = BuildRejection(payload, "CONFLICT",
                        rejectReason ?? $"Actor is busy executing active task '{_actor.ActiveTaskId}'.", retryable: true);
                    return false;
                }

                rejectResult = earlyPayload ?? BuildRejection(payload, "REJECTED",
                    rejectReason ?? "Execution rejected.", retryable: false);
                return false;
            }

            rejectResult = null;
            return true;
        }
    }

    /// <summary>
    /// Core entry point to start one explicit native agricultural/husbandry action.
    /// </summary>
    public bool TryStartNativeAction(
        NativeActionRequest request,
        EnvelopeDto? envelope,
        out NativeActionResult? earlyResult,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_taskLock)
        {
            if (_nativeActionMachine is null)
            {
                rejectReason = "Native farming/husbandry actions are not available (no native action adapter configured).";
                earlyResult = null;
                return false;
            }

            if (_cancelledTaskIds.Contains(request.TaskId) || _cancelledTaskIds.Contains(request.CommandId))
            {
                rejectReason = "Task was cancelled prior to execution.";
                earlyResult = null;
                return false;
            }

            if (!TryCheckIdle(out rejectReason))
            {
                earlyResult = null;
                return false;
            }

            _currentExecuteEnvelope = envelope;
            _currentExecuteCommandId = request.CommandId;

            if (!_nativeActionMachine.Start(request, out earlyResult))
            {
                rejectReason = earlyResult?.ErrorMessage ?? "State machine start rejected.";
                Log($"{request.SkillId} rejected (commandId={request.CommandId}): {rejectReason}", StardewModdingAPI.LogLevel.Warn);
                return false;
            }

            Log($"{request.SkillId} accepted (commandId={request.CommandId}, taskId={request.TaskId}, targets={request.Targets.Count}).");
            rejectReason = null;
            return true;
        }
    }

    private SkillResultPayload BuildRejection(SkillExecutePayload payload, string code, string message, bool retryable, Dictionary<string, object>? extraDetails = null)    {
        Dictionary<string, object>? details = null;
        if (extraDetails is not null)
        {
            details = new Dictionary<string, object>(extraDetails);
            var native = CaptureNativeUi();
            if (native != null) details["native"] = native;
        }
        return new SkillResultPayload(
            CommandId: payload.CommandId,
            TaskId: payload.TaskId,
            TerminalState: "rejected",
            CompletedCount: 0,
            SkippedCount: 0,
            FailedCount: 0,
            FinalWorldRevision: _observer.WorldRevision,
            Effects: new List<Dictionary<string, object>>(),
            Error: new SkillResultError(code, message, null, retryable),
            SkillId: payload.SkillId,
            Details: details
        );
    }

    private void HandleWaterZoneCompleted(WaterZoneResult result)
    {
        lock (_taskLock)
        {
            _lastResult = result;
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandleHarvestZoneCompleted(HarvestZoneResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandleChestActionCompleted(ChestActionResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandleHoeZoneCompleted(HoeZoneResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandlePlantZoneCompleted(PlantZoneResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandleShippingCompleted(ShippingResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandlePurchaseCompleted(PurchaseResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private void HandleNavigationCompleted(NavigationResult result)
    {
        lock (_taskLock)
        {
            CompleteExecution(result.ToTransportPayload());
        }
    }

    private Dictionary<string, object> InspectMachinesWithAccess(string location)
    {
        var result = _observer.InspectMachines(location);
        result["operationAccess"] = OperationAccessObserver.Observe(_observer, _navigator, _actor, location);
        return result;
    }

    private void HandleNativeActionCompleted(NativeActionResult result)
    {
        lock (_taskLock)
        {
            var payload = result.ToTransportPayload();
            if (result.SkillId is "place-items" or "remove-items" or "rotate-furniture" && result.Effects.Count > 0 && payload.Details is { } details)
            {
                try
                {
                    var changed = result.Effects.Where(effect => effect.Tile != null).Select(effect => effect.Tile!.Value).ToArray();
                    details["nearbyOperationAccess"] = OperationAccessObserver.Observe(_observer, _navigator, _actor, _actor.LocationName, changed);
                }
                catch (Exception error)
                {
                    // The world action has already happened. An observation failure must
                    // not turn a successful placement into a missing/failure receipt.
                    details["nearbyOperationAccess"] = new { observationStatus = "unavailable", error = error.Message };
                }
            }
            CompleteExecution(payload);
        }
    }

    /// <summary>
    /// Unified completion path for every skill: emit skill.result, bump the world
    /// revision, push a fresh snapshot, and raise the persistence signal.
    /// </summary>
    private void CompleteExecution(SkillResultPayload payload)
    {
        _lastSkillResultPayload = payload;

        if (_transportServer != null && _currentExecuteEnvelope != null)
        {
            _ = _transportServer.SendSkillResultAsync(
                payload,
                _currentExecuteEnvelope.MessageId,
                _currentExecuteEnvelope.IdempotencyKey
            );
        }

        // Push a fresh world snapshot after each completed execution so clients
        // (MCP query_farm_work, planners) always see current world state and revision.
        if (_transportServer != null)
        {
            _observer.BumpRevision();
            var freshSnapshot = CaptureCurrentSnapshot(_observer.WorldRevision);
            _ = _transportServer.SendSnapshotAsync(freshSnapshot, _observer.WorldRevision);
        }

        OnExecutionCompleted?.Invoke();
    }

    public void OnCancelSkill(SkillCancelPayload payload, EnvelopeDto envelope)
    {
        lock (_taskLock)
        {
            if (!string.IsNullOrEmpty(payload.CommandId))
            {
                _cancelledTaskIds.Add(payload.CommandId);
            }
            if (envelope != null && !string.IsNullOrEmpty(envelope.CorrelationId))
            {
                _cancelledTaskIds.Add(envelope.CorrelationId);
            }
            var target = !string.IsNullOrEmpty(envelope?.CorrelationId)
                ? envelope.CorrelationId : payload.CommandId;
            if (_restRequest is { } rest && (target == rest.CommandId || target == rest.TaskId))
            {
                CancelRestTask();
                return;
            }
            var active = ActiveMachine;
            if (active != null && (string.Equals(target, _currentExecuteCommandId, StringComparison.Ordinal)
                || string.Equals(target, active.ActiveTaskId, StringComparison.Ordinal)))
            {
                active.RequestCancel(payload.Reason);
            }
        }
    }

    public void OnPauseSkill(SkillPausePayload payload, EnvelopeDto envelope)
    {
        lock (_taskLock)
        {
            if (HasRestTask) PauseRestTask();
            else ActiveMachine?.RequestPause();
        }
    }

    public void OnResumeSkill(SkillResumePayload payload, EnvelopeDto envelope)
    {
        lock (_taskLock)
        {
            if (HasRestTask) ResumeRestTask();
            else ActiveMachine?.Resume();
        }
    }

    /// <summary>
    /// Pushes a periodic data refresh snapshot on game time changes (every 10-minute game tick).
    /// Keeps worldRevision unchanged so task completion / revision-based concurrency semantics are unaffected.
    /// </summary>
    public void OnTimeChanged(int newTime)
    {
        if (_transportServer != null)
        {
            var freshSnapshot = CaptureCurrentSnapshot(_observer.WorldRevision);
            _ = _transportServer.SendSnapshotAsync(freshSnapshot, _observer.WorldRevision);
            _log?.Invoke($"Periodic snapshot refresh on TimeChanged ({newTime}) pushed at revision {_observer.WorldRevision}.", StardewModdingAPI.LogLevel.Trace);
        }
    }

    /// <summary>
    /// §2.4 Player backpack aggregate for milestone-completion verification:
    /// stacks summed per distinct item name, empty/null slots skipped, capped at
    /// <paramref name="maxItems"/>. Never throws: a partially readable inventory
    /// degrades to fewer (or zero) entries and verification just lacks evidence.
    /// </summary>
    private static List<PlayerItemDto> BuildPlayerItemsSnapshot(int maxItems)
    {
        var result = new List<PlayerItemDto>();
        if (maxItems <= 0) return result;

        try
        {
            var items = Game1.player?.Items;
            if (items == null) return result;

            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item == null) continue;
                string name = item.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (index.TryGetValue(name, out int pos))
                {
                    long summed = (long)result[pos].Quantity + item.Stack;
                    result[pos] = result[pos] with { Quantity = (int)Math.Min(summed, int.MaxValue) };
                }
                else
                {
                    index[name] = result.Count;
                    result.Add(new PlayerItemDto(name, Math.Max(item.Stack, 1)));
                    if (result.Count >= maxItems) break;
                }
            }
        }
        catch
        {
            // Verification simply runs without item evidence.
        }
        return result;
    }

    public WorldSnapshotPayload CaptureCurrentSnapshot(long worldRevision)
    {
        lock (_taskLock)
        {
            var activeMachine = ActiveMachine;
            // Companion wallet is a real per-save fact the compact decision
            // context needs; read it strictly read-only and keep it unknown when
            // it cannot be confirmed (never a fabricated zero).
            int? companionMoney = null;
            string? companionMoneyStatus = null;
            try
            {
                var gameFarmer = _actor.GameFarmer;
                if (gameFarmer != null && Game1.player?.team != null)
                {
                    companionMoney = Game1.player.team.GetMoney(gameFarmer).Value;
                    companionMoneyStatus = "ok";
                }
                else
                {
                    companionMoneyStatus = "missing";
                }
            }
            catch
            {
                companionMoney = null;
                companionMoneyStatus = "missing";
            }

            var companion = new CompanionSnapshot(
                LocationId: _actor.LocationName,
                TileX: _actor.Tile.X,
                TileY: _actor.Tile.Y,
                FacingDirection: (int)_actor.Facing,
                Stamina: _actor.Stamina,
                MaxStamina: (int)_actor.MaxStamina,
                WaterCanLevel: _actor.WaterLeft,
                MaxWaterCanLevel: _actor.MaxWater,
                HasWateringCan: true,
                Activity: Rest.IsResting ? GetActivityStatus() : activeMachine is not null ? DescribeActivity(activeMachine) : "idle",
                AvailableMoney: companionMoney,
                MoneyStatus: companionMoneyStatus,
                RestState: Rest.State,
                Bedtime: Rest.Bedtime,
                SleepStartedAt: Rest.SleepStartedAt,
                ActiveCommandId: activeMachine is not null || _restRequest != null ? _currentExecuteCommandId : null
            );

            // Farm work describes the Farm even while the companion is indoors.
            // Local farming helpers and companion/world poses retain their own map.
            FarmWorkSnapshot farmWork;
            string locationName = _actor.LocationName ?? _observer.CurrentLocationName ?? "Farm";
            const string farmWorkLocation = "Farm";
            try
            {
                var workItems = _observer.ScanFarmWork(farmWorkLocation);
                if (workItems.Count > 0)
                {
                    // Preserve actual cultivated layout even when all young crops are watered.
                    // Connected native soil, not candidate debris or inferred model ownership.
                    var soil = workItems.GroupBy(w => w.Tile).ToDictionary(g => g.Key, g => g.First());
                    var remainingSoil = soil.Keys.ToHashSet();
                    var plots = new List<CultivatedPlotSnapshot>();
                    while (remainingSoil.Count > 0)
                    {
                        var seed = remainingSoil.OrderBy(t => t.Y).ThenBy(t => t.X).First();
                        remainingSoil.Remove(seed);
                        var pending = new Queue<TileCoordinate>();
                        pending.Enqueue(seed);
                        var component = new List<TileCoordinate>();
                        while (pending.Count > 0)
                        {
                            var tile = pending.Dequeue();
                            component.Add(tile);
                            foreach (var neighbor in tile.CardinalNeighbors())
                                if (remainingSoil.Remove(neighbor)) pending.Enqueue(neighbor);
                        }
                        int x = component.Min(t => t.X), y = component.Min(t => t.Y);
                        plots.Add(new CultivatedPlotSnapshot(x, y,
                            component.Max(t => t.X) - x + 1, component.Max(t => t.Y) - y + 1,
                            component.Count, component.Count(t => soil[t].HasCrop)));
                    }
                    var orderedPlots = plots.OrderByDescending(p => p.SoilCount).ThenBy(p => p.Y).ThenBy(p => p.X).ToList();
                    var unwatered = workItems
                        .Where(w => !w.IsWatered && !w.IsDead)
                        .Select(w => new TileCoord(w.Tile.X, w.Tile.Y))
                        .ToList();

                    var cropUnwatered = workItems
                        .Where(w => !w.IsWatered && w.HasCrop && !w.IsDead)
                        .Select(w => new TileCoord(w.Tile.X, w.Tile.Y))
                        .ToList();

                    int totalUnwatered = unwatered.Count;
                    const int maxReportedTiles = 64;
                    bool isTruncated = totalUnwatered > maxReportedTiles;
                    var reportedTiles = isTruncated ? unwatered.Take(maxReportedTiles).ToList() : unwatered;

                    var matureCrops = workItems
                        .Where(w => w.IsHarvestable && !w.IsDead)
                        .Select(w => new MatureCropTile(w.Tile.X, w.Tile.Y, w.CropId ?? "", w.RequiresScythe))
                        .ToList();
                    int matureCount = matureCrops.Count;
                    bool matureTruncated = matureCount > MaxReportedMatureCrops;
                    var reportedMature = matureTruncated
                        ? matureCrops.Take(MaxReportedMatureCrops).ToList()
                        : matureCrops;

                    bool cropTruncated = cropUnwatered.Count > maxReportedTiles;
                    var reportedCropUnwatered = cropTruncated
                        ? cropUnwatered.Take(maxReportedTiles).ToList()
                        : cropUnwatered;

                    farmWork = new FarmWorkSnapshot(
                        TilledUnwateredTiles: reportedTiles,
                        TilledUnwateredCount: totalUnwatered,
                        IsTruncated: isTruncated,
                        MatureCropCount: matureCount,
                        MatureCrops: reportedMature,
                        MatureCropsTruncated: matureTruncated,
                        CropUnwateredTiles: reportedCropUnwatered,
                        CropUnwateredCount: cropUnwatered.Count,
                        CropUnwateredTruncated: cropTruncated,
                        DeadCropCount: workItems.Count(w => w.IsDead),
                        LocationId: farmWorkLocation,
                        ObservationStatus: "observed",
                        Scope: "location",
                        CultivatedPlots: orderedPlots.Take(8).ToList(),
                        CultivatedPlotCount: orderedPlots.Count,
                        CultivatedPlotsTruncated: orderedPlots.Count > 8,
                        TotalCropCount: soil.Values.Count(w => w.HasCrop)
                    );
                }
                else
                {
                    farmWork = FarmWorkSnapshot.CreateEmpty(farmWorkLocation, "observed") with { Scope = "location" };
                }
            }
            catch
            {
                farmWork = FarmWorkSnapshot.CreateEmpty(farmWorkLocation, "unavailable");
            }

            var world = new WorldStateSnapshot(
                CurrentLocation: _observer.CurrentLocationName ?? locationName,
                TimeOfDay: _observer.TimeOfDay > 0 ? _observer.TimeOfDay : 600,
                Season: _observer.CurrentSeason ?? "spring",
                DayOfMonth: _observer.DayOfMonth > 0 ? _observer.DayOfMonth : 1,
                IsRaining: _observer.IsRaining,
                FarmWork: farmWork,
                Year: Game1.year > 0 ? Game1.year : 1,
                WeatherIcon: _observer.WeatherIcon,
                PlayerItems: BuildPlayerItemsSnapshot(MaxReportedPlayerItems),
                PlayerMoney: Game1.player?.Money,
                PlayerStamina: Game1.player?.Stamina,
                PlayerMaxStamina: Game1.player?.MaxStamina,
                Native: CaptureNativeUi()
            );

            // Companion inventory section
            CompanionInventorySnapshot inventory;
            try
            {
                var slots = _actor.GetInventorySnapshot()
                .Select(i => new InventorySlotSnapshot(i.SlotIndex, i.ItemId, i.Name, i.DisplayName, i.Stack, i.Quality, i.IsTool,
                    i.IsTool ? i.UpgradeLevel : null))
                    .ToList();
                inventory = new CompanionInventorySnapshot(
                    Capacity: _actor.InventoryCapacity,
                    FreeSlots: _actor.FreeInventorySlots,
                    Slots: slots
                );
            }
            catch
            {
                inventory = new CompanionInventorySnapshot(0, 0, new List<InventorySlotSnapshot>());
            }

            // Farm chests section (normal chests only, capped)
            ChestsSnapshot chests;
            try
            {
                var scanned = _observer.ScanChests("Farm");
                bool chestsTruncated = scanned.Count > MaxReportedChests;
                var reportedChests = (chestsTruncated ? scanned.Take(MaxReportedChests) : scanned)
                    .Select(c => new ChestSnapshot(
                        Tile: new TileCoord(c.Tile.X, c.Tile.Y),
                        Capacity: c.Capacity,
                        FreeSlots: c.FreeSlots,
                        ContentsObserved: c.ContentsObserved,
                        Contents: c.Contents
                            .Select(s => new ChestSlotSnapshot(s.Slot, s.ItemId, s.Name, s.DisplayName, s.Stack, s.Quality, s.IsSeed, s.Seasons?.ToList()))
                            .ToList()
                    ))
                    .ToList();
                chests = new ChestsSnapshot(chestsTruncated, reportedChests);
            }
            catch
            {
                chests = new ChestsSnapshot(false, new List<ChestSnapshot>());
            }

            // Planting scan section (ready to plant, tillable soil, companion seeds)
            PlantingSnapshot? planting = null;
            try
            {
                var scan = _observer.ScanPlantingOptions(_observer is StardewAI.Companion.Mod.PlayerMode.PlayerKnownObserver ? "Farm" : locationName, _actor.Tile, 15, _actor);
                var seeds = scan.Seeds
                    .Select(s => new SeedItemSnapshot(
                        ItemId: s.ItemId,
                        Name: s.Name,
                        Stack: s.Stack,
                        CanPlantCurrentSeason: s.CanPlantCurrentSeason,
                        Seasons: s.Seasons.ToList(),
                        GrowthDays: s.GrowthDays,
                        Regrows: s.Regrows,
                        IsRaised: s.IsRaised
                    ))
                    .ToList();

                var tilledEmpty = scan.TilledEmptyTiles
                    .Select(t => new TileCoord(t.X, t.Y))
                    .ToList();
                var tillable = scan.TillableTiles
                    .Select(t => new TileCoord(t.X, t.Y))
                    .ToList();

                var candidateTiles = new CandidateTilesSnapshot(
                    TilledEmptyCount: scan.TotalTilledEmptyCount,
                    TilledEmptyTiles: tilledEmpty,
                    TilledEmptyTruncated: scan.TilledEmptyTruncated,
                    TillableCount: scan.TotalTillableCount,
                    TillableTiles: tillable,
                    TillableTruncated: scan.TillableTruncated
                );

                var bounds = new SearchBoundsSnapshot(
                    Center: new TileCoord(scan.SearchCenter.X, scan.SearchCenter.Y),
                    Radius: scan.SearchRadius
                );

                planting = new PlantingSnapshot(
                    Season: scan.Season,
                    DayOfMonth: scan.DayOfMonth,
                    CompanionHasHoe: scan.CompanionHasHoe,
                    Seeds: seeds,
                    CandidateTiles: candidateTiles,
                    SearchBounds: bounds,
                    ObservationStatus: "observed",
                    Scope: _observer is StardewAI.Companion.Mod.PlayerMode.PlayerKnownObserver ? "location" : "search-region",
                    LocationId: _observer is StardewAI.Companion.Mod.PlayerMode.PlayerKnownObserver ? "Farm" : locationName
                );
            }
            catch
            {
                planting = null;
            }

            // Shop scan section (default Pierre's General Store "SeedShop")
            ShopSnapshot? shop = null;            try
            {
                shop = InspectShop("SeedShop");
            }
            catch
            {
                shop = null;
            }

            // On-demand observation groups: machines and livestock are published as
            // bounded, nullable sections so a model can read each group separately
            // without dragging the whole backpack/chest picture into a farm tool.
            MachinesSnapshot? machines = null;
            try
            {
                var scan = _observer.ScanMachines(locationName, MaxReportedMachines + 1);
                bool truncated = scan.Count > MaxReportedMachines;
                var reported = (truncated ? scan.Take(MaxReportedMachines) : scan)
                    .Select(m => new MachineSnapshot(
                        Tile: new TileCoord(m.Tile.X, m.Tile.Y),
                        ItemId: m.ItemId,
                        Name: m.Name,
                        IsReady: m.IsReady,
                        MinutesUntilReady: m.MinutesUntilReady,
                        OutputItemId: m.OutputItemId,
                        OutputName: m.OutputName,
                        OutputStack: m.OutputStack,
                        OutputQuality: m.OutputQuality,
                        LastInputItemId: m.LastInputItemId,
                        HasInput: m.HasInput
                    ))
                    .ToList();
                machines = new MachinesSnapshot(truncated, reported);
            }
            catch
            {
                machines = null;
            }

            LivestockSnapshot? livestock = null;
            try
            {
                livestock = BuildLivestockSnapshot(locationName);
            }
            catch
            {
                livestock = null;
            }

            FarmingSnapshot? farming = null;
            try
            {
                var refillTiles = _observer.FindWaterRefillTiles(locationName, _actor.Tile, 12, MaxReportedRefillTiles + 1);
                bool refillTruncated = refillTiles.Count > MaxReportedRefillTiles;
                var reportingRefill = (refillTruncated ? refillTiles.Take(MaxReportedRefillTiles) : refillTiles)
                    .Select(t => new TileCoord(t.X, t.Y))
                    .ToList();

                var groundItems = _observer.ScanGroundItems(locationName, _actor.Tile, 16, MaxReportedGroundItems + 1);
                bool groundTruncated = groundItems.Count > MaxReportedGroundItems;
                var reportedGround = (groundTruncated ? groundItems.Take(MaxReportedGroundItems) : groundItems)
                    .Select(g => new GroundItemSnapshot(
                        Tile: new TileCoord(g.Tile.X, g.Tile.Y),
                        Kind: g.Kind,
                        ItemId: g.ItemId,
                        Name: g.Name,
                        Stack: g.Stack,
                        IsDropped: g.IsDropped,
                        IsWeed: g.IsWeed,
                        CanBeGrabbed: g.CanBeGrabbed,
                        ClearTool: g.ClearTool,
                        IsStone: g.IsStone,
                        IsTwig: g.IsTwig,
                        Quality: g.Quality
                    ))
                    .ToList();

                var fertilized = new List<TileCoord>();
                foreach (var workItem in _observer.ScanFarmWork(locationName))
                {
                    if (_observer.HasFertilizer(locationName, workItem.Tile))
                        fertilized.Add(new TileCoord(workItem.Tile.X, workItem.Tile.Y));
                }

                List<string> companionTools;
                try { companionTools = _actor.GetToolNames().OrderBy(n => n).ToList(); }
                catch { companionTools = new List<string>(); }

                var choppable = _observer.ScanChoppableTrees(locationName, _actor.Tile, 16, MaxReportedChoppableTrees + 1);
                bool choppableTruncated = choppable.Count > MaxReportedChoppableTrees;
                var reportedChoppable = (choppableTruncated ? choppable.Take(MaxReportedChoppableTrees) : choppable)
                    .Select(t => new ChoppableTreeSnapshot(
                        Tile: new TileCoord(t.Tile.X, t.Tile.Y),
                        Kind: t.Kind,
                        GrowthStage: t.GrowthStage,
                        Tapped: t.Tapped,
                        Width: t.Width,
                        Height: t.Height
                    ))
                    .ToList();

                farming = new FarmingSnapshot(
                    Location: locationName,
                    RefillWaterTiles: reportingRefill,
                    GroundItems: reportedGround,
                    GroundItemsTruncated: groundTruncated,
                    FertilizedTiles: fertilized,
                    CompanionTools: companionTools,
                    ChoppableTrees: reportedChoppable,
                    ChoppableTreesTruncated: choppableTruncated,
                    RefillWaterCenter: new TileCoord(_actor.Tile.X, _actor.Tile.Y),
                    RefillWaterTilesTruncated: refillTruncated
                );
            }
            catch
            {
                farming = null;
            }

            return new WorldSnapshotPayload(
                CapturedRevision: worldRevision,
                Companion: companion,
                World: world,
                FarmWork: farmWork,
                Inventory: inventory,
                Chests: chests,
                Planting: planting,
                Shop: shop,
                Machines: machines,
                Livestock: livestock,
                Farming: farming,
                ProductionSignals: _observer.GetProductionSignals().ToList(),
                ProductionSignalsTruncated: _observer.ProductionSignalsTruncated,
                ActorMode: ActorGuards.IsPlayerBound(_actor) ? "player" : "companion",
                ControlOwner: PlayerAuthority?.AgentOwns == true ? "agent" : "human",
                ActorMultiplayerId: _actor.GameFarmer?.UniqueMultiplayerID,
                ObservedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
            );
        }
    }

    private LivestockSnapshot BuildLivestockSnapshot(string locationName)
    {
        var scan = _observer.ScanLivestock(locationName, MaxReportedAnimalBuildings, MaxReportedAnimals);
        return new LivestockSnapshot(
                    BuildingsTruncated: scan.BuildingsTruncated,
                    AnimalsTruncated: scan.AnimalsTruncated,
                    Buildings: scan.Buildings
                        .Select(b => new AnimalBuildingSnapshot(
                            BuildingType: b.BuildingType,
                            IndoorsName: b.IndoorsName,
                            Location: b.LocationName,
                            Tile: new TileCoord(b.Tile.X, b.Tile.Y),
                            DoorTile: new TileCoord(b.DoorTile.X, b.DoorTile.Y),
                            AnimalDoorOpen: b.AnimalDoorOpen,
                            DoorStateKnown: b.DoorStateKnown,
                            AnimalCount: b.AnimalCount,
                            AnimalLimit: b.AnimalLimit,
                            HayCount: b.HayCount,
                            HayCapacity: b.HayCapacity,
                            SiloHayCount: b.SiloHayCount,
                            Animals: b.Animals.Select(ToAnimalSnapshot).ToList(),
                            BuildingId: b.BuildingId, ResidentCount: b.ResidentCount, ResidentAnimalIds: b.ResidentAnimalIds,
                            HumanDoorTile: b.HumanDoorTile is { } humanDoor ? new TileCoord(humanDoor.X, humanDoor.Y) : null
                        ))
                        .ToList(),
                    RoamingAnimals: scan.RoamingAnimals.Select(ToAnimalSnapshot).ToList(), RoamingScopeLocationId: locationName
                );
    }

    private ShopSnapshot InspectShop(string shopId)
    {
        var scan = _observer.ScanShop(shopId, _actor);
        return new ShopSnapshot(
            ShopId: scan.ShopId, Status: scan.Status, IsOpen: scan.IsOpen,
            OwnerPresent: scan.OwnerPresent, ClosedMessage: scan.ClosedMessage,
            Owners: scan.Owners.ToList(), Currency: scan.Currency,
            AvailableMoney: scan.AvailableMoney, MoneyStatus: scan.MoneyStatus,
            ItemsCount: scan.Items.Count,
            Items: scan.Items.Select(i => new ShopItemSnapshot(
                ItemId: i.ItemId, Name: i.Name, Price: i.Price, Stock: i.Stock,
                IsInfiniteStock: i.IsInfiniteStock, TradeItem: i.TradeItem,
                TradeItemCount: i.TradeItemCount, LimitedStockMode: i.LimitedStockMode,
                ActionsOnPurchase: i.ActionsOnPurchase?.ToList(), Category: i.Category,
                IsSeed: i.IsSeed)).ToList(),
            ErrorMessage: scan.ErrorMessage, LocationId: scan.LocationId,
            InteractionTile: scan.InteractionTile.HasValue
                ? new TileCoord(scan.InteractionTile.Value.X, scan.InteractionTile.Value.Y) : null);
    }

    private Dictionary<string, object> InspectLivestock(string locationName)
    {
        if (!_observer.LocationExists(locationName)) throw new ArgumentException($"Location '{locationName}' is not loaded.");
        var scan = BuildLivestockSnapshot(locationName);
        var observed = scan.Buildings.SelectMany(b => b.Animals).Concat(scan.RoamingAnimals)
            .Select(a => a.AnimalId).ToHashSet();
        var missing = scan.Buildings.SelectMany(b => b.ResidentAnimalIds ?? Array.Empty<string>())
            .Where(id => !observed.Contains(id)).Distinct().ToArray();
        return new()
        {
            ["locationId"] = locationName, ["roamingScopeLocationId"] = locationName,
            ["buildings"] = scan.Buildings, ["roamingAnimals"] = scan.RoamingAnimals,
            ["buildingsTruncated"] = scan.BuildingsTruncated, ["animalsTruncated"] = scan.AnimalsTruncated,
            ["unobservedResidentIds"] = missing, ["capturedRevision"] = _observer.WorldRevision
        };
    }

    private static AnimalSnapshot ToAnimalSnapshot(AnimalScanInfo animal) => new(
        Name: animal.Name,
        AnimalType: animal.AnimalType,
        DisplayType: animal.DisplayType,
        Age: animal.Age,
        Happiness: animal.Happiness,
        Fullness: animal.Fullness,
        Friendship: animal.Friendship,
        ProduceReady: animal.ProduceReady,
        CurrentProduceId: animal.CurrentProduceId,
        HarvestType: animal.HarvestType,
        RequiredTool: animal.RequiredTool,
        BuildingType: animal.BuildingType,
        Location: animal.LocationName,
        Tile: new TileCoord(animal.Tile.X, animal.Tile.Y),
        WasPetToday: animal.WasPetToday,
        WasAutoPetToday: animal.WasAutoPetToday, AnimalId: animal.AnimalId, HomeBuildingId: animal.HomeBuildingId,
        SleepingBlocksPetting: animal.SleepingBlocksPetting
    );

    private static string DescribeActivity(ISkillExecutionMachine machine)    {
        return machine switch
        {
            WaterZoneStateMachine => "watering",
            HarvestZoneStateMachine => "harvesting",
            ChestActionStateMachine chest => chest.CurrentRequest?.Kind == ChestActionKind.Organize ? "organizing" : chest.CurrentRequest?.Kind == ChestActionKind.Withdraw ? "withdrawing" : "depositing",
            HoeZoneStateMachine => "hoeing",
            PlantZoneStateMachine => "planting",
            ShippingStateMachine => "shipping",
            PurchaseStateMachine => "purchasing",
            NativeActionStateMachine native => DescribeNativeActivity(native.CurrentRequest?.Kind),
            NavigationStateMachine => "navigating",
            WaitStateMachine => "waiting",
            _ => "working"
        };
    }

    private static string DescribeNativeActivity(NativeActionKind? kind) => kind switch
    {
        NativeActionKind.RefillWateringCan => "refilling",
        NativeActionKind.ApplyFertilizer => "fertilizing",
        NativeActionKind.ClearDebris => "clearing",
        NativeActionKind.PickupItems => "picking-up",
        NativeActionKind.InsertMachine => "loading-machine",
        NativeActionKind.CollectMachine => "collecting-machine",
        NativeActionKind.PetAnimal => "petting",
        NativeActionKind.FeedAnimals => "feeding",
        NativeActionKind.ToggleAnimalDoor => "toggling-door",
        NativeActionKind.CollectAnimalProduce => "collecting-produce",
        NativeActionKind.ChopTree => "chopping",
        _ => "working"
    };

    public string GetActivityLabel()
    {
        if (Rest.IsResting)
            return Rest.IsDaytimeRest ? $"休息恢复 {_actor.Stamina:0}/{Rest.RecoveryTarget ?? _actor.MaxStamina:0}" : "回家休息";
        var machine = ActiveMachine;
        if (machine == null) return "";
        string label = DescribeActivity(machine) switch
        {
            "watering" => "浇水", "harvesting" => "收获", "navigating" => "赶路", "waiting" => "等待",
            "chopping" => "砍树", "clearing" => "清理", "picking-up" => "拾取",
            "refilling" => "补水", "depositing" => "存放物品", "withdrawing" => "取物",
            "planting" => "播种", "hoeing" => "锄地", "eating" => "进食", _ => "工作中"
        };
        return machine.TotalTargets > 0
            ? $"{label} {Math.Clamp(machine.CurrentTargetIndex, 0, machine.TotalTargets)}/{machine.TotalTargets}" : label;
    }

    public string GetActivityStatus()
    {
        if (Rest.IsResting) return Rest.Paused || Rest.TaskPaused ? "paused" : Rest.State;
        var machine = ActiveMachine;
        if (machine is null) return "idle";
        string activity = DescribeActivity(machine);
        if (machine.IsPaused) return "paused";
        return machine.TotalTargets > 0
            ? $"{activity} {Math.Clamp(machine.CurrentTargetIndex + 1, 1, machine.TotalTargets)}/{machine.TotalTargets}"
            : activity;
    }

    public void OnTransportDisconnected(string reason)
    {
        lock (_taskLock)
        {
            if (_restRequest != null) { Rest.Wake(); FinishRest("cancelled"); }
            ActiveMachine?.RequestCancel($"Transport disconnected: {reason}");
        }
    }
}
