using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewAI.Companion.Mod.Adapters;
using StardewAI.Companion.Mod.Avatar;
using StardewAI.Companion.Mod.Domain;
using StardewAI.Companion.Mod.Navigation;
using StardewAI.Companion.Mod.Observation;

namespace StardewAI.Companion.Mod.Execution;

/// <summary>
/// Tick-driven lifecycle shared by the explicit native agricultural/husbandry
/// skills (refill-watering-can, apply-fertilizer, clear-debris, chop-tree,
/// pickup-items, insert-machine, collect-machine, pet-animal, feed-animals,
/// toggle-animal-door, collect-animal-produce).
///
/// It reuses the standard execution guarantees every other skill has: single-task
/// dispatch, safe pause/resume/cancel boundaries, optional game-clock budget,
/// no-progress timeout, per-target verification and native results only. The
/// action-specific native work lives in <see cref="INativeActionAdapter"/>; this
/// machine never fabricates an effect.
/// </summary>
public sealed class NativeActionStateMachine : ISkillExecutionMachine
{
    private const float WalkPixelsPerTick = 4f;
    private const int MaxReplansPerTarget = 3;
    private const long MaxNoProgressTicks = 3600;
    private const int ActionDurationTicks = 8;
    private const int MinToolAnimationTicks = 18;
    private const int MaxToolAnimationTicks = 90;

    private readonly IFarmerActor _actor;
    private readonly CompanionAvatar? _avatar;
    private readonly IWorldObserver _observer;
    private readonly SameMapNavigator _navigator;
    private readonly INativeActionAdapter _adapter;
    private readonly Action<string, LogLevel>? _log;

    private readonly object _stateLock = new();

    private NativeActionRequest? _currentRequest;
    private List<NativeActionTarget> _pendingTargets = new();
    private int _currentTargetIndex;
    private NativeActionTarget _currentTarget = null!;
    private List<PathStep> _currentPath = new();
    private int _currentPathIndex;
    private int _replanCount;
    private int _actionTicks;
    private bool _actionEffectExecuted;
    private bool _nativeToolAnimation;
    private NativeActionStepResult? _lastStepResult;
    private string? _firstPreconditionMessage;

    private readonly List<NativeActionEffect> _completed = new();
    private readonly List<NativeActionEffect> _skipped = new();
    private readonly List<NativeActionEffect> _failed = new();
    private Dictionary<(string ItemId, int Quality), int>? _inventoryBefore;
    private float _staminaUsed;
    private int _totalCost;
    private int _waterUsed;
    private long _elapsedTicks;
    private readonly ExecutionProgressWatchdog _progressWatchdog = new();
    private int _startClock;
    private bool _playerActionRequired;

    private volatile bool _cancelRequested;
    private volatile string? _cancelReason;
    private volatile bool _pauseRequested;

    public ExecutionState CurrentState { get; private set; } = ExecutionState.Created;
    public bool IsExecuting => CurrentState is ExecutionState.Validating or ExecutionState.Preparing
        or ExecutionState.Navigating or ExecutionState.Facing or ExecutionState.Acting or ExecutionState.Verifying
        or ExecutionState.Paused or ExecutionState.Cancelling;
    public bool IsPaused => CurrentState == ExecutionState.Paused;
    public NativeActionResult? FinalResult { get; private set; }

    public NativeActionRequest? CurrentRequest => _currentRequest;
    public string? ActiveTaskId => _currentRequest?.TaskId;
    public int TotalTargets => _pendingTargets.Count;
    public int CurrentTargetIndex => _currentTargetIndex;

    public event Action<NativeActionResult>? OnCompleted;
    public event Action<string>? OnNotification;

    /// <summary>
    /// Structured progress for the currently running native action (Q5). Phases are
    /// the real state-machine phases: started / navigating / acting / verifying /
    /// completed / failed / skipped. <c>total</c> is the real target count.
    /// </summary>
    public event Action<NativeActionProgress>? OnProgress;

    private NativeActionProgress? _lastProgress;

    public NativeActionProgress? LastProgress => _lastProgress;

    private void EmitProgress(string phase, string? reasonCode = null)
    {
        var request = _currentRequest;
        if (request is null)
            return;

        int total = _pendingTargets.Count;
        var progress = new NativeActionProgress(
            Action: request.SkillId,
            Phase: phase,
            Completed: _completed.Count,
            Total: total,
            ReasonCode: reasonCode);
        _lastProgress = progress;
        try { OnProgress?.Invoke(progress); }
        catch (Exception ex) { Log($"Progress listener threw: {ex.Message}", LogLevel.Warn); }
    }

    public NativeActionStateMachine(
        IFarmerActor actor,
        IWorldObserver observer,
        SameMapNavigator navigator,
        INativeActionAdapter adapter,
        CompanionAvatar? avatar = null,
        Action<string, LogLevel>? log = null)
    {
        _actor = actor ?? throw new ArgumentNullException(nameof(actor));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _avatar = avatar;
        _log = log;
    }

    private void Log(string message, LogLevel level = LogLevel.Info) => _log?.Invoke(message, level);

    // BeginUsingTool is the actor's watering/pour lifecycle and requires water.
    // Refill must reach its native adapter even when the real can is empty.

    public bool Start(NativeActionRequest request, out NativeActionResult? earlyTerminalResult)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_stateLock)
        {
            _currentRequest = request;
            _inventoryBefore = ActorGuards.IsPlayerBound(_actor) ? SnapshotNativeInventory() : null;
            _completed.Clear();
            _skipped.Clear();
            _failed.Clear();
            _staminaUsed = 0f;
            _totalCost = 0;
            _waterUsed = 0;
            _elapsedTicks = 0;
            _progressWatchdog.Reset();
            _replanCount = 0;
            _actionTicks = 0;
            _actionEffectExecuted = false;
            _nativeToolAnimation = false;
            _lastStepResult = null;
            _firstPreconditionMessage = null;
            _playerActionRequired = false;
            _startClock = _observer.TimeOfDay;
            _cancelRequested = false;
            _cancelReason = null;
            _pauseRequested = false;
            FinalResult = null;

            CurrentState = ExecutionState.Validating;

            if (request.Targets.Count == 0)
            {
                CurrentState = ExecutionState.Rejected;
                earlyTerminalResult = FinishExecution(ExecutionState.Rejected, "Target list cannot be empty.", "INVALID_PARAMETERS");
                return false;
            }

            // The observer's current map belongs to the player. Native actions run
            // on the companion, which may have navigated into a different interior.
            string companionLocation = _actor.LocationName;
            bool sameMap = string.Equals(companionLocation, request.LocationId, StringComparison.OrdinalIgnoreCase);
            bool selfTargeted = request.Kind is NativeActionKind.FeedAnimals or NativeActionKind.BuildBuilding or NativeActionKind.UpgradeBuilding or NativeActionKind.PurchaseAnimal;
            if (!sameMap && !selfTargeted)
            {
                CurrentState = ExecutionState.Rejected;
                earlyTerminalResult = FinishExecution(ExecutionState.Rejected,
                    $"Location mismatch: Companion is on map '{companionLocation}', but request specifies '{request.LocationId}'.",
                    "LOCATION_MISMATCH");
                return false;
            }

            if (request.MaxGameMinutes < 0)
            {
                CurrentState = ExecutionState.Rejected;
                earlyTerminalResult = FinishExecution(ExecutionState.Rejected,
                    $"Invalid maxGameMinutes: {request.MaxGameMinutes}. Must be non-negative; 0 means no time limit.", "INVALID_PARAMETERS");
                return false;
            }

            _pendingTargets = request.Targets.ToList();
            _currentTargetIndex = 0;
            _actor.SetActiveTask(request.TaskId);
            CurrentState = ExecutionState.Preparing;
            Log($"{request.SkillId} started: {_pendingTargets.Count} target(s) on '{request.LocationId}' (commandId={request.CommandId}).");
            EmitProgress("started");

            earlyTerminalResult = null;
            return true;
        }
    }

    public void RequestPause()
    {
        lock (_stateLock)
        {
            if (IsExecuting && !IsPaused)
            {
                _pauseRequested = true;
                Log($"{_currentRequest?.SkillId} pause requested (task={ActiveTaskId}).");
            }
        }
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (CurrentState == ExecutionState.Paused)
            {
                _pauseRequested = false;
                CurrentState = ExecutionState.Preparing;
                Log($"{_currentRequest?.SkillId} resumed (task={ActiveTaskId}).");
            }
        }
    }

    public void RequestCancel(string reason = "Cancellation requested.")
    {
        lock (_stateLock)
        {
            if (IsExecuting && CurrentState is not (ExecutionState.Cancelling or ExecutionState.Cancelled))
            {
                _cancelRequested = true;
                _cancelReason = reason;
                Log($"{_currentRequest?.SkillId} cancel requested: {reason} (task={ActiveTaskId}).");
            }
        }
    }

    public void Update(GameTime? time, long tickCount)
    {
        lock (_stateLock)
        {
            if (!IsExecuting) return;
            if (IsPaused && _cancelRequested)
            {
                FinishExecution(ExecutionState.Cancelled, _cancelReason ?? "Cancelled by request.", "CANCELLED");
                return;
            }
            if (IsPaused) return;

            if (_pauseRequested && CurrentState is ExecutionState.Navigating or ExecutionState.Facing or ExecutionState.Preparing)
            {
                _pauseRequested = false;
                CurrentState = ExecutionState.Paused;
                _actor.Halt();
                _avatar?.SetAnimation("idle");
                OnNotification?.Invoke("AI Companion: Task paused.");
                return;
            }

            if (_cancelRequested && CurrentState is not (ExecutionState.Cancelling or ExecutionState.Cancelled))
                CurrentState = ExecutionState.Cancelling;

            _elapsedTicks++;

            if (_progressWatchdog.HasTimedOut(_elapsedTicks, MaxNoProgressTicks, _actor, CurrentTargetIndex))
            {
                Log($"{_currentRequest?.SkillId} no-progress timeout exceeded ({MaxNoProgressTicks} ticks). Terminating.", LogLevel.Warn);
                FinishExecution(ExecutionState.Failed, "Execution made no progress within the stall timeout.", "TIMEOUT");
                return;
            }

            int elapsedMinutes = IWorldObserver.CalculateGameMinutesElapsed(_startClock, _observer.TimeOfDay);
            if (_currentRequest is not null && _currentRequest.MaxGameMinutes > 0 && elapsedMinutes > _currentRequest.MaxGameMinutes)
            {
                Log($"{_currentRequest.SkillId} budget exceeded: {elapsedMinutes} > {_currentRequest.MaxGameMinutes} minutes.", LogLevel.Warn);
                FinishExecution(_completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Failed,
                    "Game-clock minute budget exceeded.", "BUDGET_EXCEEDED");
                return;
            }

            try
            {
                switch (CurrentState)
                {
                    case ExecutionState.Preparing:
                        HandlePreparing();
                        break;
                    case ExecutionState.Navigating:
                        HandleNavigating();
                        break;
                    case ExecutionState.Facing:
                        HandleFacing();
                        break;
                    case ExecutionState.Acting:
                        HandleActing(time, tickCount);
                        break;
                    case ExecutionState.Verifying:
                        HandleVerifying();
                        break;
                    case ExecutionState.Cancelling:
                        FinishExecution(ExecutionState.Cancelled, _cancelReason ?? "Cancelled by request.", "CANCELLED");
                        break;
                }
            }
            catch (Exception ex)
            {
                Log($"Native action phase {CurrentState} failed: {ex}", LogLevel.Error);
                try { if (_actor.IsUsingTool) _actor.EndUsingTool(); }
                catch (Exception cleanup) { Log($"Tool cleanup failed: {cleanup.Message}", LogLevel.Warn); }
                if (_currentTarget is not null)
                    _failed.Add(new NativeActionEffect(Describe(_currentTarget), "failed", "native-action-exception", Tile: _currentTarget.Tile));
                FinishExecution(_completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Failed,
                    ex.Message, "NATIVE_ACTION_EXCEPTION");
            }
        }
    }

    private void HandlePreparing()
    {
        if (CheckPauseOrCancel()) return;

        if (_currentTargetIndex >= _pendingTargets.Count)
        {
            var terminal = SelectTerminalState(out var errorMessage, out var errorCode);
            FinishExecution(terminal, errorMessage, errorCode);
            return;
        }

        _currentTarget = _pendingTargets[_currentTargetIndex];
        var alternatives = _adapter.GetInteractionTargets(_actor, _currentRequest!, _currentTarget);
        if (alternatives.Count > 1)
        {
            var reachable = alternatives.Select(target => (Target: target,
                Path: _navigator.FindPathToInteract(_actor, _currentRequest!.LocationId, target.Tile)))
                .Where(candidate => candidate.Path.Success).OrderBy(candidate => candidate.Path.Steps.Count).FirstOrDefault();
            if (reachable.Target != null)
                _currentTarget = _pendingTargets[_currentTargetIndex] = reachable.Target;
        }
        if (IsReadyToInteract())
        {
            CurrentState = ExecutionState.Facing;
            return;
        }

        var pathResult = FindInteractionPath();
        if (!pathResult.Success || pathResult.Steps.Count == 0)
        {
            _skipped.Add(new NativeActionEffect(Describe(_currentTarget), "skipped", "unreachable", Tile: _currentTarget.Tile));
            _currentTargetIndex++;
            CurrentState = ExecutionState.Preparing;
            return;
        }

        _currentPath = pathResult.Steps.ToList();
        _currentPathIndex = 0;
        _replanCount = 0;
        CurrentState = ExecutionState.Navigating;
        EmitProgress("navigating");
    }

    private void HandleNavigating()
    {
        if (_currentPathIndex >= _currentPath.Count)
        {
            _actor.Halt();
            CurrentState = IsReadyToInteract()
                ? ExecutionState.Facing
                : ExecutionState.Preparing;
            return;
        }

        var targetStep = _currentPath[_currentPathIndex];
        var targetTile = targetStep.Tile;
        if (ActorGuards.HasReachedWalkingTile(_actor, targetTile)) {
            _actor.Halt(); _currentPathIndex++; return;
        }
        var targetPixel = ActorGuards.WalkingTargetPixel(_actor, targetTile);
        var currentPixel = _actor.PixelPosition;

        if (_observer.IsPlayerOnTile(_currentRequest!.LocationId, targetTile))
        {
            _actor.Halt();
            _replanCount++;
            if (_replanCount > MaxReplansPerTarget)
            {
                _skipped.Add(new NativeActionEffect(Describe(_currentTarget), "skipped", "player-obstruction", Tile: _currentTarget.Tile));
                _currentTargetIndex++;
                CurrentState = ExecutionState.Preparing;
                return;
            }

            var replan = FindInteractionPath();
            if (!replan.Success || replan.Steps.Count == 0)
            {
                _skipped.Add(new NativeActionEffect(Describe(_currentTarget), "skipped", "unreachable", Tile: _currentTarget.Tile));
                _currentTargetIndex++;
                CurrentState = ExecutionState.Preparing;
                return;
            }

            _currentPath = replan.Steps.ToList();
            _currentPathIndex = 0;
            return;
        }

        var diff = targetPixel - currentPixel;
        float dist = diff.Length();

        if (ActorGuards.IsPlayerBound(_actor))
        {
            _actor.MovePixels(diff.X, diff.Y);
            return;
        }
        if (dist <= WalkPixelsPerTick)
        {
            if (!ActorGuards.TryFinishWalkingStep(_actor, targetPixel)) return;
            _currentPathIndex++;
        }
        else
        {
            diff.Normalize();
            _actor.Facing = targetStep.Facing;
            _actor.MovePixels(diff.X * WalkPixelsPerTick, diff.Y * WalkPixelsPerTick);
        }
    }

    private void HandleFacing()
    {
        if (_currentTarget.Tile != _actor.Tile)
            _actor.Face(DirectionToAdjacent(_actor.Tile, _currentTarget.Tile));

        _actionTicks = 0;
        _actionEffectExecuted = false;
        _lastStepResult = null;
        _nativeToolAnimation = false;
        if (_currentRequest!.Kind == NativeActionKind.EatFood && _actor is FarmerMechanicsActor eatingActor)
        {
            try { eatingActor.BeginEating(_currentRequest.ItemId); _nativeToolAnimation = true; }
            catch (Exception ex) { eatingActor.EndUsingTool(); Log($"Eating animation unavailable: {ex.Message}", LogLevel.Warn); }
            CurrentState = ExecutionState.Acting;
            return;
        }
        var animationTool = _adapter.GetAnimationTool(_actor, _currentRequest!, _currentTarget);
        if (ActorGuards.IsPlayerBound(_actor) && animationTool is null && _currentRequest!.Kind is NativeActionKind.RefillWateringCan) {
            FinishExecution(ExecutionState.Failed,"The requested native tool/target is unavailable; no action was performed.","NATIVE_TOOL_UNAVAILABLE"); return;
        }
        if (animationTool is not null)
        {
            try { _actor.BeginUsingTool(animationTool); _nativeToolAnimation = true; }
            catch (Exception ex) { _actor.EndUsingTool(); Log($"{animationTool} animation unavailable: {ex.Message}", LogLevel.Warn);
                if (ActorGuards.IsPlayerBound(_actor)) { FinishExecution(ExecutionState.Failed,ex.Message,"NATIVE_TOOL_START_FAILED"); return; }
            }
        }
        CurrentState = ExecutionState.Acting;
    }

    private bool IsReadyToInteract()
    {
        // Native solid-object placement rejects the player's own footprint.
        // Use the same adjacent approach for every placement, including floors,
        // so a following upper-layer item never executes from inside its tile.
        if (_currentRequest!.Kind is NativeActionKind.PlaceItems or NativeActionKind.RotateFurniture)
            return _actor.Tile.IsAdjacentTo(_currentTarget.Tile);
        if (_currentRequest!.Kind == NativeActionKind.MoveBuilding)
            return _actor.Tile == new TileCoordinate(_currentTarget.Tile.X - 1, _currentTarget.Tile.Y)
                || _actor.Tile == new TileCoordinate(_currentTarget.Tile.X, _currentTarget.Tile.Y - 1);
        return _actor.Tile == _currentTarget.Tile || _actor.Tile.IsAdjacentTo(_currentTarget.Tile);
    }

    private PathResult FindInteractionPath()
    {
        if (_currentRequest!.Kind != NativeActionKind.MoveBuilding)
            return _navigator.FindPathToInteract(_actor, _currentRequest.LocationId, _currentTarget.Tile);
        // The destination is the new building's top-left origin. North and west are
        // guaranteed outside every positive-sized footprint; east/south may be inside.
        // Use explicit endpoints because FindPathToInteract accepts an already-adjacent actor.
        var north = new TileCoordinate(_currentTarget.Tile.X, _currentTarget.Tile.Y - 1);
        var west = new TileCoordinate(_currentTarget.Tile.X - 1, _currentTarget.Tile.Y);
        return new[] {
            _navigator.FindPath(_currentRequest.LocationId, _actor.Tile, north, FacingDirection.Down),
            _navigator.FindPath(_currentRequest.LocationId, _actor.Tile, west, FacingDirection.Right)
        }.Where(p => p.Success).OrderBy(p => p.Steps.Count).FirstOrDefault()
            ?? PathResult.Failed("No reachable standing tile outside the building destination footprint.");
    }

    private void HandleActing(GameTime? time, long tickCount)
    {
        _actionTicks++;
        var phase = _nativeToolAnimation ? _actor.UpdateToolAnimation(time, tickCount) : ToolAnimationPhase.None;


        bool effectDue = _nativeToolAnimation
            ? phase is ToolAnimationPhase.EffectPoint or ToolAnimationPhase.Completed || _actionTicks >= MaxToolAnimationTicks / 2
            : _actionTicks >= ActionDurationTicks / 2;
        if (ActorGuards.IsPlayerBound(_actor) && _nativeToolAnimation)
            effectDue=phase is ToolAnimationPhase.EffectPoint or ToolAnimationPhase.Completed;
        if (!_actionEffectExecuted && effectDue)
        {
            _actionEffectExecuted = true;
            _lastStepResult = _adapter.Execute(_actor, _currentRequest!, _currentTarget);
            // Settle this round's real resource deltas immediately. Cancel,
            // monotonic timeout or the game-clock budget can terminate the
            // machine while this result is still pending in Acting (before it
            // ever reaches Verifying), and every terminal path must report
            // exactly what the round consumed. Settled here once, Verifying
            // never adds it again.
            _staminaUsed += _lastStepResult.StaminaCost;
            _totalCost += _lastStepResult.TotalCost;
            _waterUsed += _lastStepResult.WaterUsed;
        }

        bool finished = _nativeToolAnimation
            ? _actionTicks >= MinToolAnimationTicks && (phase == ToolAnimationPhase.Completed || _actionTicks >= MaxToolAnimationTicks)
            : _actionTicks >= ActionDurationTicks;
        if (ActorGuards.IsPlayerBound(_actor) && _nativeToolAnimation && phase != ToolAnimationPhase.Completed && _actionTicks >= MaxToolAnimationTicks) {
            FinishExecution(ExecutionState.Failed,"Native tool did not finish within its animation limit.","NATIVE_TOOL_TIMEOUT"); return;
        }
        if (finished)
        {
            if (_nativeToolAnimation) { _actor.EndUsingTool(); _nativeToolAnimation = false; }
            CurrentState = ExecutionState.Verifying;
        }
    }

    private void HandleVerifying()
    {
        var result = _lastStepResult;
        string targetLabel = Describe(_currentTarget);

        if (result is null)
        {
            _failed.Add(new NativeActionEffect(targetLabel, "failed", "no-result", Tile: _currentTarget.Tile));
        }
        else if (result.Success)
        {
            // Resource deltas were already settled when the adapter returned
            // (see HandleActing); this stage only records the per-target effect.
            _completed.Add(new NativeActionEffect(targetLabel, result.State, null, result.ItemId, result.ItemCount, _currentTarget.Tile, result.CollectedItems, result.Furniture));
            EmitProgress("verifying", result.State);
            // Water tiles are alternative refill sources, not separate jobs.
            // Once the native adapter confirms a refill, the whole request is satisfied.
            if (_currentRequest!.Kind == NativeActionKind.RefillWateringCan)
            {
                _currentTargetIndex++;
                FinishExecution(ExecutionState.Succeeded, null, null);
                return;
            }
        }
        else if (result.PreconditionFailed)
        {
            _skipped.Add(new NativeActionEffect(targetLabel, "skipped", result.SkipReason, result.ItemId, 0, _currentTarget.Tile));
            _firstPreconditionMessage ??= result.ErrorMessage;
            _playerActionRequired |= result.PlayerActionRequired;
            EmitProgress("waiting", result.SkipReason);
            if (_currentRequest!.Kind == NativeActionKind.RefillWateringCan &&
                string.Equals(result.SkipReason, "already-full", StringComparison.OrdinalIgnoreCase))
            {
                // The requested state is already true. Other water sources are
                // alternatives, so visiting them cannot improve this result.
                _currentTargetIndex++;
                FinishExecution(ExecutionState.Succeeded, null, null);
                return;
            }
        }
        else if (result.InProgress)
        {
            // Multi-tick actions (e.g. chop-tree waiting out the native fall
            // animation) stay on the same target: no effect is recorded yet and
            // the target index does not advance. This round's resource deltas
            // were already settled when the adapter returned (see HandleActing),
            // including the zero delta of a wait-only round.
            EmitProgress("acting", result.State);
            if (_actor.IsExhausted)
            {
                _currentTargetIndex++;
                FinishExecution(_completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Failed,
                    "Companion stamina exhausted.", "STAMINA_EXHAUSTED");
                return;
            }
            if (CheckPauseOrCancel()) return;
            CurrentState = ExecutionState.Preparing;
            return;
        }
        else
        {
            _failed.Add(new NativeActionEffect(targetLabel, "failed", result.ErrorMessage, result.ItemId, 0, _currentTarget.Tile, result.CollectedItems));
            // Resource deltas were already settled when the adapter returned
            // (see HandleActing), so the failure is recorded without dropping
            // or repeating the round's real consumption.
            _playerActionRequired |= result.PlayerActionRequired;
            EmitProgress("failed", result.ErrorMessage);
        }

        if (_actor.IsExhausted)
        {
            _currentTargetIndex++;
            FinishExecution(_completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Failed,
                "Companion stamina exhausted.", "STAMINA_EXHAUSTED");
            return;
        }

        _currentTargetIndex++;

        if (CheckPauseOrCancel()) return;

        CurrentState = ExecutionState.Preparing;
    }

    public static bool IsSatisfiedSkipReason(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) return false;
        return reason.StartsWith("already-", StringComparison.OrdinalIgnoreCase)
            || string.Equals(reason, "no-work", StringComparison.OrdinalIgnoreCase);
    }

    private ExecutionState SelectTerminalState(out string? errorMessage, out string? errorCode)
    {
        errorMessage = null;
        errorCode = null;

        if (_failed.Count > 0)
        {
            errorMessage = _failed[0].Reason;
            errorCode = "TARGET_FAILED";
            return _completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Failed;
        }

        var unfulfilledSkip = _skipped.FirstOrDefault(s => !IsSatisfiedSkipReason(s.Reason));
        if (unfulfilledSkip is not null)
        {
            errorCode = unfulfilledSkip.Reason ?? "PRECONDITION_FAILED";
            errorMessage = _firstPreconditionMessage ?? $"Precondition not satisfied: {unfulfilledSkip.Reason}.";
            return _completed.Count > 0 ? ExecutionState.PartiallySucceeded : ExecutionState.Rejected;
        }

        return ExecutionState.Succeeded;
    }

    private bool CheckPauseOrCancel()
    {
        if (_cancelRequested)
        {
            CurrentState = ExecutionState.Cancelling;
            return true;
        }

        if (_pauseRequested)
        {
            CurrentState = ExecutionState.Paused;
            Log($"{_currentRequest?.SkillId} paused at safe boundary (task={ActiveTaskId}).");
            return true;
        }

        return false;
    }

    private NativeActionResult FinishExecution(ExecutionState terminalState, string? errorMessage, string? errorCode)
    {
        CurrentState = terminalState;
        _actor.SetActiveTask(null);
        _actor.Halt();

        int elapsedMinutes = IWorldObserver.CalculateGameMinutesElapsed(_startClock, _observer.TimeOfDay);

        EmitProgress(
            terminalState switch
            {
                ExecutionState.Succeeded => "completed",
                ExecutionState.PartiallySucceeded => "partial",
                ExecutionState.Rejected => "rejected",
                ExecutionState.Cancelled => "cancelled",
                _ => "failed"
            },
            errorCode);

        var result = new NativeActionResult(
            commandId: _currentRequest?.CommandId ?? "unknown",
            taskId: _currentRequest?.TaskId ?? "unknown",
            skillId: _currentRequest?.SkillId ?? "native-action",
            finalState: terminalState,
            effects: _completed.ToList(),
            skipped: _skipped.ToList(),
            failed: _failed.ToList(),
            staminaUsed: _staminaUsed,
            waterUsed: _waterUsed,
            gameMinutesElapsed: elapsedMinutes,
            finalWorldRevision: _observer.WorldRevision,
            errorMessage: errorMessage ?? (_failed.Count > 0 ? _failed[0].Reason : null),
            errorCode: errorCode ?? (_failed.Count > 0 ? "TARGET_FAILED" : null),
            retryRecommended: false,
            playerActionRequired: _playerActionRequired,
            progress: _lastProgress,
            totalCost: _totalCost,
            inventoryDelta: MeasureNativeInventoryDelta()
        );

        FinalResult = result;
        Log($"{result.SkillId} finished: {terminalState} - {_completed.Count} completed, {_skipped.Count} skipped, {_failed.Count} failed.");

        OnCompleted?.Invoke(result);
        return result;
    }

    private Dictionary<(string ItemId, int Quality), int> SnapshotNativeInventory()
    {
        var totals = new Dictionary<(string, int), int>();
        if (_actor.GameFarmer is not { } farmer) return totals;
        foreach (var item in farmer.Items)
        {
            if (item is null) continue;
            var key = (item.QualifiedItemId, item.Quality);
            totals.TryGetValue(key, out var count);
            totals[key] = count + item.Stack;
        }
        return totals;
    }

    private IReadOnlyList<Dictionary<string, object>>? MeasureNativeInventoryDelta()
    {
        if (_inventoryBefore is null) return null;
        var after = SnapshotNativeInventory();
        return _inventoryBefore.Keys.Union(after.Keys).Select(key =>
        {
            _inventoryBefore.TryGetValue(key, out var beforeCount);
            after.TryGetValue(key, out var afterCount);
            return new Dictionary<string, object> { ["itemId"] = key.ItemId,
                ["quality"] = key.Quality, ["before"] = beforeCount,
                ["after"] = afterCount, ["delta"] = afterCount - beforeCount };
        }).Where(row => (int)row["delta"] != 0).ToArray();
    }

    private static string Describe(NativeActionTarget target) =>
        string.IsNullOrEmpty(target.TargetId) ? target.Tile.ToString() : $"{target.TargetId}@{target.Tile}";

    public void StepTicks(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Update(null, i);
            if (!IsExecuting) break;
        }
    }

    private static FacingDirection DirectionToAdjacent(TileCoordinate from, TileCoordinate to)
    {
        int dx = to.X - from.X;
        int dy = to.Y - from.Y;

        if (Math.Abs(dx) >= Math.Abs(dy))
            return dx > 0 ? FacingDirection.Right : FacingDirection.Left;
        return dy > 0 ? FacingDirection.Down : FacingDirection.Up;
    }
}
