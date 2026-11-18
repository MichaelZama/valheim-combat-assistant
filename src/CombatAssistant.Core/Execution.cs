namespace CombatAssistant.Core;

public sealed class ActionLedger
{
    public TransactionState State { get; private set; }
    public RequestId? Id { get; private set; }
    public Decision? Decision { get; private set; }
    public bool IsBusy => State != TransactionState.Idle;
    public double LastMonotonicTime => lastTime;
    private long epoch = -1, sequence, lastCycle = -1;
    private double submittedAt, settleAfter, lastTime = -1;

    // A repeated or late scene notification must not erase an unresolved request.
    public void Reset(long newEpoch)
    {
        if (newEpoch < 0 || newEpoch <= epoch) return;
        epoch = newEpoch;
        State = TransactionState.Idle;
        Id = null;
        Decision = null;
        lastCycle = -1;
        // The monotonic clock continues across scenes; simulation time may restart.
    }

    private bool TimeValid(double now) => double.IsFinite(now) && now >= 0 && now >= lastTime;

    public RequestId? Reserve(Decision decision, double monotonicTime)
    {
        if (IsBusy || decision.IsNone || !Enum.IsDefined(decision.Kind) || decision.Epoch != epoch ||
            decision.Cycle < 0 || decision.Cycle <= lastCycle || sequence == long.MaxValue || !TimeValid(monotonicTime) ||
            !double.IsFinite(decision.Target) || !double.IsFinite(decision.Deadline) || decision.Target < 0 ||
            decision.Target > decision.Deadline) return null;
        if (decision.Kind == ActionKind.Dodge)
        {
            if (decision.Direction is null || !Enum.IsDefined(decision.Direction.Value) || decision.Threat is null) return null;
        }
        else
        {
            // A potion request must name one exact, consumable stack whose kind matches the action.
            bool validItem = decision.Item is { ValidPosition: true, Quantity: > 0, CanConsume: Knowledge.Yes } item
                && !string.IsNullOrWhiteSpace(item.Identity)
                && decision.Potion is not null
                && item.Prefab == decision.Potion.Prefab
                && PotionKinds.ActionFor(decision.Potion.Kind) == decision.Kind;
            if (!validItem) return null;
        }
        lastCycle = decision.Cycle;
        Decision = decision;
        Id = new(epoch, ++sequence);
        State = TransactionState.Planned;
        submittedAt = lastTime = monotonicTime;
        return Id;
    }

    public bool Record(RequestId id, Receipt receipt, double now, Settings settings)
    {
        if (id != Id || State != TransactionState.Planned) return false;
        // The call may have submitted an action even if its receipt/time is malformed.
        if (!TimeValid(now) || !settings.CommonValid || !Enum.IsDefined(receipt))
        {
            State = TransactionState.Unknown;
            return false;
        }
        lastTime = now;
        State = receipt switch
        {
            Receipt.Submitted => TransactionState.Submitted,
            Receipt.Rejected or Receipt.NotSubmitted => TransactionState.Rejected,
            _ => TransactionState.Unknown
        };
        settleAfter = now + settings.RejectedBackoff;
        if (!double.IsFinite(settleAfter)) State = TransactionState.Unknown;
        return true;
    }

    public bool Observe(RequestId id, bool confirmed, double now, Settings settings)
    {
        if (id != Id || State is not (TransactionState.Planned or TransactionState.Submitted or TransactionState.Unknown) ||
            !TimeValid(now) || !settings.CommonValid) return false;
        var nextSettle = now + (confirmed ? settings.Separation : settings.RejectedBackoff);
        if (!double.IsFinite(nextSettle)) return false;
        lastTime = now;
        State = confirmed ? TransactionState.Confirmed : TransactionState.Rejected;
        settleAfter = nextSettle;
        // Evidence received synchronously inside the gateway is stronger than its later receipt.
        return true;
    }

    public bool Tick(double now, Knowledge vanillaReady, Settings settings)
    {
        if (!TimeValid(now) || !settings.CommonValid || !Enum.IsDefined(vanillaReady)) return false;
        lastTime = now;
        if (State == TransactionState.Submitted && now - submittedAt >= settings.ConfirmationTimeout)
            State = TransactionState.Unknown;
        if (State is TransactionState.Confirmed or TransactionState.Rejected) State = TransactionState.Settling;
        if (State == TransactionState.Settling && vanillaReady == Knowledge.Yes && now >= settleAfter)
        {
            State = TransactionState.Idle;
            Id = null;
            Decision = null;
        }
        return true;
    }
}

public sealed class AssistantEngine
{
    public ActionLedger Ledger { get; } = new();
    private readonly IVanillaActionGateway gateway;
    private long epoch = -1, lastCycle = -1;
    private double lastSim = -1, lastMono = -1;
    private bool dodgeFault, potionFault;
    public string? LastFault { get; private set; }

    public AssistantEngine(IVanillaActionGateway gateway) => this.gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
    public void Suspend() => Release();

    private void Release()
    {
        try { gateway.ReleaseSyntheticContribution(); }
        catch (Exception ex) { dodgeFault = potionFault = true; LastFault = "Cleanup: " + ex.GetType().Name; }
    }

    public Decision Step(WorldSnapshot s, Settings settings, Func<WorldSnapshot> captureCommit)
    {
        // Validate before changing epoch or clocks: corrupt data cannot clear reservations.
        if (!SnapshotGuard.HeaderValid(s)) { Release(); return Decision.None(s ?? new(), "InvalidSnapshot"); }
        if (s.Epoch < epoch) { Release(); return Decision.None(s, "StaleEpoch"); }
        if (s.MonotonicTime < lastMono || s.MonotonicTime < Ledger.LastMonotonicTime) { Release(); return Decision.None(s, "StaleSnapshot"); }
        if (s.Epoch != epoch)
        {
            Release();
            epoch = s.Epoch;
            Ledger.Reset(epoch);
            lastCycle = -1;
            lastSim = -1;
        }
        if (s.Cycle <= lastCycle || s.SimTime < lastSim) { Release(); return Decision.None(s, "StaleSnapshot"); }
        lastCycle = s.Cycle;
        lastSim = s.SimTime;
        lastMono = s.MonotonicTime;
        s = s with { DodgeCapability = s.DodgeCapability && !dodgeFault, PotionCapability = s.PotionCapability && !potionFault };
        var decision = Arbiter.Decide(s, settings, Ledger);
        if (decision.IsNone || decision.Target > s.SimTime || settings.DryRun) { Release(); return decision; }
        WorldSnapshot fresh;
        try { fresh = captureCommit(); }
        catch (Exception ex) { LastFault = "Capture: " + ex.GetType().Name; Release(); return Decision.None(s, "CaptureFailed"); }
        if (!SnapshotGuard.HeaderValid(fresh)) { Release(); return Decision.None(s, "CommitChanged"); }
        var check = Arbiter.Decide(fresh with
        {
            DodgeCapability = fresh.DodgeCapability && !dodgeFault,
            PotionCapability = fresh.PotionCapability && !potionFault
        }, settings, Ledger);
        if (!fresh.Allowed || fresh.Epoch != decision.Epoch || fresh.Cycle != decision.Cycle || fresh.Revision != decision.Revision ||
            fresh.SimTime < s.SimTime || fresh.MonotonicTime < s.MonotonicTime || fresh.SimTime > decision.Deadline ||
            check.IsNone || check.Kind != decision.Kind || check.Target > fresh.SimTime || check.Item != decision.Item ||
            !SnapshotGuard.SamePotion(check.Potion, decision.Potion) || check.Direction != decision.Direction || check.Threat != decision.Threat)
        {
            Release();
            return Decision.None(fresh, "CommitChanged");
        }
        lastMono = fresh.MonotonicTime;
        var id = Ledger.Reserve(decision, fresh.MonotonicTime);
        if (id is null) { Release(); return Decision.None(fresh, "PendingRequest"); }
        try
        {
            var receipt = decision.Kind == ActionKind.Dodge
                ? gateway.RequestDodge(new(id.Value, decision.Direction!.Value, decision.Deadline))
                : gateway.RequestPotion(new(id.Value, decision.Item!.X, decision.Item.Y, decision.Item.Identity, decision.Item.Prefab, decision.Deadline));
            Ledger.Record(id.Value, receipt, fresh.MonotonicTime, settings);
        }
        catch (Exception ex)
        {
            Ledger.Record(id.Value, Receipt.Unknown, fresh.MonotonicTime, settings);
            if (decision.Kind == ActionKind.Dodge) dodgeFault = true; else potionFault = true;
            LastFault = "Gateway: " + ex.GetType().Name;
        }
        finally { Release(); }
        return decision;
    }
}
