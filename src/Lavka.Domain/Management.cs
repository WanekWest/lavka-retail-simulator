using Lavka.Contracts;

namespace Lavka.Domain;

public sealed partial class GameEngine
{
    public Guid? Execute(GameState state, GameCommandDto command)
    {
        if (command.CommandId == Guid.Empty) throw new GameRuleException("invalid_command_id", "Требуется номер команды.");
        _ = Store(state, command.StoreId);
        if (command.Kind == GameCommands.Order)
            return PlaceOrder(state, command.StoreId, command.ProductId ?? "", command.Quantity, command.CommandId);
        if (command.Kind == GameCommands.Price)
        {
            ChangePrice(state, command.StoreId, command.ProductId ?? "", command.Price);
            return null;
        }
        state.Apply(work =>
        {
            var s = Store(work, command.StoreId);
            switch (command.Kind)
            {
                case GameCommands.Rule:
                case GameCommands.ResetForecast:
                    Configure(work, s, Product(s, command.ProductId), command);
                    break;
                case GameCommands.Withdraw:
                case GameCommands.Redeposit:
                case GameCommands.Transfer:
                    MoveMoney(work, s, command);
                    break;
                case GameCommands.Upgrade:
                case GameCommands.OpenBranch:
                    if (s != work.Kiosk) throw new GameRuleException("wrong_store", "Развитие запускается из первой точки.");
                    Expand(work, command);
                    break;
                case GameCommands.OutsideWork:
                    var rec = Recovery(work, s);
                    if (!rec.CanStartWork) throw new GameRuleException("work_unavailable", rec.Reason!);
                    s.WorkId = command.CommandId;
                    s.WorkDue = work.GameTimeMilliseconds + rules.WorkMinutes * Minute;
                    s.LastWorkDay = Day(work.GameTimeMilliseconds);
                    Activity(work, s, "outside-work", null, 0, "Владелец принял подработку.");
                    break;
                case GameCommands.Resume:
                    if (!s.Suspended || s.Debt != 0)
                        throw new GameRuleException("cannot_resume", "Возобновление доступно после полной уплаты долга приостановленной точки.");
                    long now = work.GameTimeMilliseconds;
                    s.Suspended = false;
                    s.Today.HadTrading = true;
                    s.Today.FullDay = AtOpening(work, s);
                    s.Today.Fee = rules.Stages[s.Stage].Fee;
                    SetFirstSlot(s, now, CeilingMinute(now));
                    s.ReadyAt = now;
                    Activity(work, s, "resume", null, 0, "Точка снова открыта.");
                    break;
                default:
                    throw new GameRuleException("unknown_command", "Неизвестное действие.");
            }
        });
        return command.CommandId;
    }

    private bool AtOpening(GameState world, KioskState store) =>
        world.GameTimeMilliseconds % rules.DayLength == 0 && store.NextSlot == world.GameTimeMilliseconds;

    private void SetFirstSlot(KioskState store, long now, long firstSlot)
    {
        store.NextSlot = firstSlot;
        store.PendingStartSlot = firstSlot == now && now % rules.DayLength != 0 ? now : null;
    }

    private void Configure(GameState world, KioskState store, ProductRule p, GameCommandDto cmd)
    {
        var policy = store.Policies[p.Id];
        if (cmd.Kind == GameCommands.Rule)
        {
            if (cmd.Threshold < 0 || cmd.Threshold >= rules.Stages[store.Stage].Capacity || !rules.Coverages.Contains(cmd.CoveragePercent))
                throw new GameRuleException("invalid_rule", "Порог должен помещаться на складе, а покрытие — входить в список доступных.");
            policy.Enabled = cmd.Enabled;
            policy.Threshold = cmd.Threshold;
            policy.Coverage = cmd.CoveragePercent;
            Activity(world, store, "rule", p.Id, 0, $"Изменено правило закупки: {p.Name}.");
            return;
        }
        int previous = policy.Current;
        policy.Previous = previous;
        policy.Current = p.Prior * 100;
        policy.Epoch++;
        policy.Version++;
        policy.SampleDays = 0;
        policy.LastSampleDay = null;
        policy.LastObserved = null;
        policy.Accepted = 0;
        policy.Refused = 0;
        int day = Day(world.GameTimeMilliseconds);
        policy.LearnFromDay = AtOpening(world, store) ? day : day + 1;
        ForecastChange(world, store, p, "reset", previous, null, day);
        Activity(world, store, "reset-forecast", p.Id, 0, $"Прогноз вернулся к исходной оценке: {p.Name}.");
    }

    public WalletDto SnapshotWallet(GameState state) => new(state.Wallet, state.TotalWithdrawn, state.TotalRedeposited);

    private FinanceLimitsDto Limits(GameState state, KioskState store)
    {
        var net = Stores(state).Sum(s => s.Profit);
        long available = Free(store) - store.Debt;
        long unallocated = Math.Max(0, net) - state.TotalWithdrawn;
        long heldForFee = store.Today.HadTrading ? store.Today.Fee : 0;
        long withdrawal = Math.Max(0, Math.Min(unallocated, Math.Max(0, available) - heldForFee));
        long transfer = store.Suspended || state.Station is null ? 0 : Math.Max(0, available);
        return new(withdrawal, state.Wallet, transfer);
    }

    public MoneyPreviewDto PreviewMoney(GameState state, MoneyPreviewRequestDto request)
    {
        var source = Store(state, request.StoreId);
        var limits = Limits(state, source);
        KioskState? target = null;
        long max;
        switch (request.Kind)
        {
            case GameCommands.Withdraw: max = limits.MaximumWithdrawal; break;
            case GameCommands.Redeposit: max = limits.MaximumRedeposit; break;
            case GameCommands.Transfer:
                target = Store(state, request.TargetStoreId);
                if (target == source) throw new GameRuleException("same_store", "Выберите другую точку.");
                max = limits.MaximumTransfer;
                break;
            default: throw new GameRuleException("invalid_money_action", "Неизвестный вид денежной операции.");
        }
        long amount = request.Amount;
        string? reason = amount <= 0 ? "Сумма должна быть положительной." :
            amount > max ? $"Доступно не более {Rubles(max)}." : null;
        long cash = source.Cash;
        long wallet = state.Wallet;
        long? targetCash = target?.Cash;
        if (reason is null)
        {
            switch (request.Kind)
            {
                case GameCommands.Withdraw: cash -= amount; wallet += amount; break;
                case GameCommands.Redeposit:
                    cash += amount;
                    wallet -= amount;
                    cash -= Math.Min(source.Debt, cash - Reserved(source));
                    break;
                case GameCommands.Transfer:
                    cash -= amount;
                    long after = target!.Cash + amount;
                    targetCash = after - Math.Min(target.Debt, after - Reserved(target));
                    break;
            }
        }
        return new(request.Kind, request.StoreId, request.TargetStoreId, amount, max, cash, targetCash,
            wallet, reason is null, reason);
    }

    private void MoveMoney(GameState world, KioskState source, GameCommandDto cmd)
    {
        var preview = PreviewMoney(world, new(cmd.Kind, cmd.Amount, cmd.StoreId, cmd.TargetStoreId));
        if (!preview.CanExecute) throw new GameRuleException("money_limit", preview.Reason!);
        if (cmd.Kind == GameCommands.Transfer)
        {
            Transfer(world, source, Store(world, cmd.TargetStoreId), cmd.Amount, cmd.CommandId);
            return;
        }
        if (cmd.Kind == GameCommands.Withdraw)
        {
            world.TotalWithdrawn += cmd.Amount;
            Post(world, source, "withdrawal", "Изъятие прибыли владельцем", cash: -cmd.Amount,
                wallet: cmd.Amount, related: cmd.CommandId, source: "player");
        }
        else
        {
            world.TotalRedeposited += cmd.Amount;
            Post(world, source, "owner-contribution", "Возврат средств из кошелька", cash: cmd.Amount,
                wallet: -cmd.Amount, related: cmd.CommandId, source: "player");
            Settle(world, source, related: cmd.CommandId);
        }
    }

    private void Transfer(GameState world, KioskState sender, KioskState recipient, long amount, Guid id)
    {
        Post(world, sender, "transfer-out", "Перевод в другую точку", cash: -amount, related: id, source: "player");
        Post(world, recipient, "transfer-in", "Получен внутренний перевод", cash: amount, related: id, source: "player");
        Settle(world, recipient, related: id);
    }

    private void Settle(GameState world, KioskState store, Guid? related = null, int? tradingDay = null)
    {
        long amount = Math.Min(store.Debt, Free(store));
        if (amount > 0)
            Post(world, store, "arrears_payment", "Из свободной кассы погашено обязательство", cash: -amount,
                debt: -amount, related: related, tradingDay: tradingDay, source: tradingDay.HasValue ? "closing" : "recovery");
    }

    private RecoveryDto Recovery(GameState world, KioskState store)
    {
        string? reason = store.WorkDue.HasValue ? "Подработка уже идёт." :
            store.LastWorkDay == Day(world.GameTimeMilliseconds) ? "Сегодня подработка уже принята." :
            !store.Suspended && Free(store) >= rules.WorkCashThreshold ? $"Доступно при простое или свободной кассе ниже {Rubles(rules.WorkCashThreshold)}." : null;
        return new(reason is null, reason, store.WorkDue, store.LastWorkDay, rules.WorkContribution,
            rules.WorkMinutes, store.Suspended && store.Debt == 0);
    }

    public IReadOnlyList<ProgressionOptionDto> SnapshotProgression(GameState state)
    {
        if (state.Station is not null) return [];
        var home = state.Kiosk;
        bool network = home.Stage == "shop";
        long expense = network ? rules.NetworkExpense : rules.UpgradeExpense;
        long capital = network ? rules.NetworkCapital : 0;
        long remain = network ? rules.NetworkRemaining : rules.UpgradeRemaining;
        long requiredCash = expense + capital + remain;
        var conditions = new List<ProgressionConditionDto>();
        void AtLeast(string label, long current, long minimum, string unit) =>
            conditions.Add(new(label, current, minimum, unit, current >= minimum));
        AtLeast(network ? "Полных прибыльных дней магазина" : "Завершено торговых дней",
            network ? home.ProfitableShopDays : home.CompletedDays, network ? rules.NetworkDays : rules.UpgradeDays, "дн.");
        AtLeast("Продано с открытия", home.Sold, network ? rules.NetworkUnits : rules.UpgradeUnits, "шт.");
        AtLeast("Свободная касса с учётом резерва", Free(home), requiredCash, "коп.");
        conditions.Add(new("Задолженность", home.Debt, 0, "коп.", home.Debt == 0));
        conditions.Add(new("Точка открыта", home.Suspended ? 0 : 1, 1, "", !home.Suspended));
        string next = network ? "branch" : "shop";
        return [new(network ? GameCommands.OpenBranch : GameCommands.Upgrade,
            network ? "Открыть «У вокзала»" : "Расширить «У дома»", conditions.All(c => c.Met),
            conditions, expense, capital, remain, rules.Stages[next].Capacity, rules.Products.Count,
            network || AtOpening(state, home) ? rules.Stages[next].Fee : home.Today.Fee,
            network ? "Отдельная касса, склад и кассир. Новая точка начинает с пустыми полками." :
                "Больше товаров и мест, выше поток покупателей, быстрее работает кассир.")];
    }

    private void Expand(GameState world, GameCommandDto cmd)
    {
        var option = SnapshotProgression(world).SingleOrDefault();
        if (option is null || option.Kind != cmd.Kind)
            throw new GameRuleException("stage_unavailable", "Этот переход сейчас недоступен.");
        if (!option.CanExecute)
            throw new GameRuleException("progression_limit", string.Join(". ", option.Conditions.Where(c => !c.Met)
                .Select(c => $"{c.Label}: {c.Current} из {c.Required} {c.Unit}")));
        var home = world.Kiosk;
        long now = world.GameTimeMilliseconds;
        int day = Day(now);
        if (cmd.Kind == GameCommands.Upgrade)
        {
            Post(world, home, "upgrade", "Обустройство магазина", cash: -option.Expense,
                profit: -option.Expense, related: cmd.CommandId, source: "player");
            bool full = AtOpening(world, home);
            home.Stage = "shop";
            home.ShopUpgradeAt = now;
            home.Today.FullDay = full;
            if (full) home.Today.Fee = rules.Stages["shop"].Fee;
            Unlock(home, full ? day : day + 1);
        }
        else
        {
            Post(world, home, "branch-setup", "Обустройство второй точки", cash: -option.Expense,
                profit: -option.Expense, related: cmd.CommandId, source: "player");
            var station = NewStore("branch", now);
            SetFirstSlot(station, now, home.NextSlot);
            world.Station = station;
            Transfer(world, home, station, option.TransferCapital, cmd.CommandId);
        }
    }
}
