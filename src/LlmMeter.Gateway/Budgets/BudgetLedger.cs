namespace LlmMeter.Gateway.Budgets;

/// <summary>Who a request's cost is attributed to. Empty means the client did not say.</summary>
public readonly record struct SpendOwner(Guid AppId, string User, string Feature)
{
    public string SubjectFor(BudgetScope scope) => scope switch
    {
        BudgetScope.User => User,
        BudgetScope.Feature => Feature,
        _ => "",
    };
}

public sealed record BudgetDenial(Budget Budget, string Subject, decimal SpentUsd, decimal ReservedUsd, DateTimeOffset ResetsAt)
{
    /// <summary>False when only the reservations of requests still running fill the budget, so a retry may work soon.</summary>
    public bool IsExhausted => SpentUsd >= Budget.LimitUsd;
}

public sealed record SubjectSpend(string Subject, decimal SpentUsd, decimal ReservedUsd);

/// <summary>
/// Keeps the spend of the current day and month in memory and decides whether a request may start.
/// </summary>
/// <remarks>
/// The price of a request is only known once it ends, so checking recorded spend alone would let any
/// number of parallel requests through. Each admitted request therefore reserves an estimate, and the
/// check and the reservation happen under one lock. A request is admitted while spent + reserved is
/// below the limit, which means the last one admitted can still cross it: the overshoot is bounded by
/// that request plus whatever the estimates got wrong.
///
/// State lives in this process. Running two gateways would give each its own ledger.
/// </remarks>
public sealed class BudgetLedger
{
    private static readonly BudgetScope[] Scopes = Enum.GetValues<BudgetScope>();
    private static readonly BudgetPeriod[] Periods = Enum.GetValues<BudgetPeriod>();

    private readonly Lock _lock = new();
    private readonly Dictionary<SpendKey, Balance> _balances = [];
    private ILookup<Guid, Budget> _budgets = Array.Empty<Budget>().ToLookup(b => b.AppId);
    private DateOnly _lastPruned;

    public void SetBudgets(IEnumerable<Budget> budgets)
    {
        var lookup = budgets.ToLookup(b => b.AppId);
        lock (_lock)
        {
            _budgets = lookup;
        }
    }

    public IReadOnlyList<Budget> Budgets
    {
        get
        {
            lock (_lock)
            {
                return [.. _budgets.SelectMany(g => g)];
            }
        }
    }

    /// <summary>Adds spend that was not reserved first, such as the history loaded at startup.</summary>
    public void AddSpend(SpendOwner owner, DateTimeOffset at, decimal amountUsd)
    {
        lock (_lock)
        {
            foreach (var balance in BalancesFor(owner, at))
            {
                balance.Spent += amountUsd;
            }
        }
    }

    public BudgetDenial? TryReserve(SpendOwner owner, DateTimeOffset now, decimal estimateUsd, out Reservation? reservation)
    {
        lock (_lock)
        {
            PruneEndedPeriods(now);

            foreach (var budget in ApplicableBudgets(owner))
            {
                var subject = owner.SubjectFor(budget.Scope);
                var balance = BalanceOf(new SpendKey(owner.AppId, budget.Scope, subject, budget.Period, budget.Period.StartOn(now)));
                if (balance.Spent + balance.Reserved >= budget.LimitUsd)
                {
                    reservation = null;
                    return new BudgetDenial(budget, subject, balance.Spent, balance.Reserved, budget.Period.ResetsAt(now));
                }
            }

            var balances = BalancesFor(owner, now).ToArray();
            foreach (var balance in balances)
            {
                balance.Reserved += estimateUsd;
            }

            reservation = new Reservation(this, balances, estimateUsd);
            return null;
        }
    }

    /// <summary>Current spend under a budget, highest first. A budget for "each user" yields one entry per user.</summary>
    public IReadOnlyList<SubjectSpend> SpendUnder(Budget budget, DateTimeOffset now)
    {
        lock (_lock)
        {
            var periodStart = budget.Period.StartOn(now);
            if (budget.Scope == BudgetScope.App || budget.Subject is not null)
            {
                var key = new SpendKey(budget.AppId, budget.Scope, budget.Subject ?? "", budget.Period, periodStart);
                var balance = _balances.GetValueOrDefault(key) ?? new Balance();
                return [new SubjectSpend(key.Subject, balance.Spent, balance.Reserved)];
            }

            var overridden = _budgets[budget.AppId]
                .Where(b => b.Scope == budget.Scope && b.Period == budget.Period && b.Subject is not null)
                .Select(b => b.Subject)
                .ToHashSet();

            return [.. _balances
                .Where(x => x.Key.AppId == budget.AppId && x.Key.Scope == budget.Scope && x.Key.Period == budget.Period
                    && x.Key.PeriodStart == periodStart && !overridden.Contains(x.Key.Subject))
                .Select(x => new SubjectSpend(x.Key.Subject, x.Value.Spent, x.Value.Reserved))
                .OrderByDescending(x => x.SpentUsd)];
        }
    }

    /// <summary>For each scope and period, the budget naming the subject wins over the one for everybody.</summary>
    private IEnumerable<Budget> ApplicableBudgets(SpendOwner owner) => _budgets[owner.AppId]
        .Where(b => b.Subject is null || b.Subject == owner.SubjectFor(b.Scope))
        .GroupBy(b => (b.Scope, b.Period))
        .Select(g => g.FirstOrDefault(b => b.Subject is not null) ?? g.First());

    private IEnumerable<Balance> BalancesFor(SpendOwner owner, DateTimeOffset at) =>
        from scope in Scopes
        from period in Periods
        select BalanceOf(new SpendKey(owner.AppId, scope, owner.SubjectFor(scope), period, period.StartOn(at)));

    private Balance BalanceOf(SpendKey key)
    {
        if (!_balances.TryGetValue(key, out var balance))
        {
            _balances[key] = balance = new Balance();
        }

        return balance;
    }

    private void PruneEndedPeriods(DateTimeOffset now)
    {
        var today = BudgetPeriod.Daily.StartOn(now);
        if (_lastPruned == today)
        {
            return;
        }

        // Requests still running across midnight hold their Balance objects directly, so settling stays safe.
        foreach (var key in _balances.Keys.Where(k => k.PeriodStart < k.Period.StartOn(now)).ToList())
        {
            _balances.Remove(key);
        }

        _lastPruned = today;
    }

    /// <summary>The estimate held for a running request, against every balance it will count towards.</summary>
    public sealed class Reservation
    {
        private readonly BudgetLedger _ledger;
        private readonly Balance[] _balances;
        private bool _settled;

        internal Reservation(BudgetLedger ledger, Balance[] balances, decimal estimateUsd)
        {
            (_ledger, _balances, EstimateUsd) = (ledger, balances, estimateUsd);
        }

        public decimal EstimateUsd { get; }

        /// <summary>Swaps the estimate for the final charge. Only the first call has an effect.</summary>
        public void Settle(decimal chargeUsd)
        {
            lock (_ledger._lock)
            {
                if (_settled)
                {
                    return;
                }

                _settled = true;
                foreach (var balance in _balances)
                {
                    balance.Reserved -= EstimateUsd;
                    balance.Spent += chargeUsd;
                }
            }
        }
    }

    internal sealed class Balance
    {
        public decimal Spent { get; set; }

        public decimal Reserved { get; set; }
    }

    private readonly record struct SpendKey(Guid AppId, BudgetScope Scope, string Subject, BudgetPeriod Period, DateOnly PeriodStart);
}
