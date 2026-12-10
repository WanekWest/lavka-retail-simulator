using Lavka.Contracts;

namespace Lavka.Domain;

public sealed partial class GameEngine
{
    public void UpgradeLegacy(GameState state, IReadOnlyList<OperationDto>? currentDayOperations = null)
    {
        if (state.FormatVersion == 2) return;
        if (state.FormatVersion is not (0 or 1) || state.Station is not null)
            throw new InvalidDataException("Неподдерживаемый формат мира.");
        state.Apply(world =>
        {
            var store = world.Kiosk;
            long now = world.GameTimeMilliseconds;
            int day = Day(now);
            var fee = rules.Stages["kiosk"].Fee;
            if (store.Shelves.Count != rules.KioskProducts.Count || rules.KioskProducts.Any(p => !store.Shelves.ContainsKey(p.Id)))
                throw new InvalidDataException("Ассортимент сохранения отличается от правил.");
            world.DeterminismId = world.SaveId;
            world.DetailedDemandSinceGameMilliseconds = now;
            store.Stage = "kiosk";
            store.OpenedDay = 1;
            store.CompletedDays = store.Suspended
                ? (int)Math.Clamp(store.NextClose / rules.DayLength - 1, 0, day - 1) : day - 1;
            bool opening = AtOpening(world, store);
            if (store.Suspended)
            {
                store.NextClose = (long)day * rules.DayLength;
                store.NextSlot = (long)(day - 1) * rules.DayLength;
            }
            Unlock(store, opening && !store.Suspended ? day : day + 1);
            // Orders already record the fixed cost and exact due time, hence their original order time is known.
            store.Orders = store.Orders.Select(o => o with
            {
                Source = "player", StoreId = Home, CreatedGameTimeMilliseconds = o.DueGameTimeMilliseconds - rules.DeliveryDelay
            }).ToList();
            var rows = currentDayOperations?.Where(o => o.TradingDay == day && o.StoreId == Home).ToArray() ?? [];
            long revenue = rows.Sum(o => o.RevenueDelta);
            var today = new TradingDayState
            {
                OpeningCash = store.Cash - rows.Sum(o => o.CashDelta),
                Revenue = revenue,
                CostOfGoods = rows.Where(o => o.Type == "sale").Sum(o => o.RevenueDelta - o.ProfitDelta),
                Sold = rows.Where(o => o.Type == "sale").Sum(o => -o.QuantityDelta),
                FullDay = opening && !store.Suspended,
                HadTrading = !store.Suspended, Fee = fee
            };
            if (day == 1)
            {
                today.OpeningCash = 0;
                today.Sold = store.Sold;
                today.Revenue = store.Revenue;
                today.CostOfGoods = store.Revenue - store.Profit;
                today.Requested = store.Requested;
                today.LostQueue = store.LostQueue;
                today.LostStock = store.LostStock;
                today.Refused = store.PriceRefused;
            }
            else
            {
                // v0.1 kept only cumulative losses. For this partial migration day we can establish
                // sales and still-pending requests; older losses are retained only in lifetime totals.
                today.Requested = today.Sold + store.Queue.Sum(c => c.Quantity);
            }
            store.Today = today;
            foreach (var pending in store.Queue)
                Demand(world, store, pending, "accepted", pending.Quantity);
            world.FormatVersion = 2;
            ValidateState(world);
        });
    }

    public void ValidateState(GameState state)
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("Некорректное сохранение: " + message);
        }
        Require(state.FormatVersion == 2 && state.SaveId != Guid.Empty && state.DeterminismId != Guid.Empty, "версия или идентификатор.");
        long now = state.GameTimeMilliseconds;
        Require(now >= 0 && state.DetailedDemandSinceGameMilliseconds >= 0 &&
            state.DetailedDemandSinceGameMilliseconds <= now, "граница наблюдений.");
        Require(state.LastOperationSequence > 0 && state.LastRuleSequence >= 0 && state.LastForecastSequence >= 0 &&
            state.LastDemandSequence >= 0, "номер записи.");
        Require(state.TotalWithdrawn >= 0 && state.TotalRedeposited >= 0 && state.Wallet >= 0 &&
            state.Wallet == state.TotalWithdrawn - state.TotalRedeposited, "кошелёк.");
        Require(state.Kiosk is { Stage: "kiosk" or "shop" } &&
            (state.Station is null || state.Kiosk.Stage == "shop" && state.Station.Stage == "branch"), "формат точек.");
        int day = Day(now);
        var orderIds = new HashSet<Guid>();
        var customers = new HashSet<Guid>();
        foreach (var store in Stores(state))
        {
            var stage = rules.Stages[store.Stage];
            Require(store.Cash >= 0 && store.Debt >= 0 && store.Revenue >= 0 &&
                (store.Debt == 0 || store.Suspended), "касса или долг.");
            long dayStart = (long)(day - 1) * rules.DayLength;
            bool firstSlotPending = store.PendingStartSlot.HasValue;
            Require(!firstSlotPending || (!store.Suspended && !store.Today.FullDay && store.ReadyAt == now &&
                store.Queue.Count == 0 && store.PendingStartSlot == now && now % Minute == 0 && now != dayStart),
                "фаза первого слота после открытия.");
            long expectedSlot = store.Suspended ? dayStart :
                firstSlotPending || now == dayStart ? now : (now / Minute + 1) * Minute;
            Require(store.NextClose == dayStart + rules.DayLength && store.NextSlot == expectedSlot && store.ReadyAt >= 0,
                "фаза смены или интервал кассира.");
            Require(!store.ShopUpgradeAt.HasValue || (store.Stage == "shop" && store.ShopUpgradeAt >= 0 && store.ShopUpgradeAt <= now),
                "время расширения магазина.");
            bool changedStageMidday = store.ShopUpgradeAt.HasValue && store.ShopUpgradeAt > dayStart;
            var openingStage = changedStageMidday ? "kiosk" : store.Stage;
            Require(store.Today.Fee == rules.Stages[openingStage].Fee && (!changedStageMidday || !store.Today.FullDay),
                "тариф и формат открытия смены.");
            Require(store.OpenedDay >= 1 && store.OpenedDay <= day && store.CompletedDays >= 0 &&
                store.CompletedDays <= day - store.OpenedDay && store.ProfitableShopDays >= 0 &&
                store.ProfitableShopDays <= store.CompletedDays, "счётчик смен.");
            Require(store.Sold >= 0 && store.LostStock >= 0 && store.LostQueue >= 0 && store.PriceRefused >= 0 &&
                store.Requested == (long)store.Sold + store.LostStock + store.LostQueue + store.Queue.Sum(c => c.Quantity),
                "баланс спроса.");
            Require(store.LastWorkDay >= 0 && store.LastWorkDay <= day && store.WorkDue.HasValue == store.WorkId.HasValue &&
                (!store.WorkDue.HasValue || store.WorkDue.Value > now && store.WorkId != Guid.Empty &&
                 store.LastWorkDay > 0 && store.WorkDue.Value - now <= rules.WorkMinutes * Minute), "подработка.");
            var expected = Products(store);
            Require(store.Shelves.Count == expected.Count && store.Policies.Count == expected.Count, "полки или правила.");
            foreach (var p in expected)
            {
                if (!store.Shelves.TryGetValue(p.Id, out var shelf) || !store.Policies.TryGetValue(p.Id, out var policy))
                    throw new InvalidDataException("Отсутствует товар или правило " + p.Id);
                Require(shelf.Stock >= 0 && shelf.Price >= p.Cost && shelf.Price <= rules.MaximumPrice(p), "остаток или ценник.");
                Require(policy.Current >= 0 && policy.Previous >= 0 && policy.Version >= 1 && policy.Epoch >= 1 &&
                    policy.SampleDays >= 0 && policy.LearnFromDay >= store.OpenedDay && policy.LearnFromDay <= (long)day + 1 &&
                    policy.LastClosedDay >= 0 && policy.LastClosedDay < day && policy.Accepted >= 0 && policy.Refused >= 0 &&
                    (policy.LastSampleDay is null || policy.LastSampleDay >= store.OpenedDay && policy.LastSampleDay < day) &&
                    policy.LastObserved is not < 0 && policy.Threshold >= 0 && policy.Threshold < stage.Capacity &&
                    rules.Coverages.Contains(policy.Coverage), "прогноз или правило закупки.");
                if (policy.LastDecision is { } decision)
                    Require(decision.StoreId == Id(store) && decision.ProductId == p.Id && decision.Sequence > 0 &&
                        decision.Sequence <= state.LastRuleSequence && decision.GameTimeMilliseconds <= now, "решение правила.");
            }
            long due = now;
            foreach (var o in store.Orders)
            {
                Require(store.Shelves.ContainsKey(o.ProductId) && o.Id != Guid.Empty && orderIds.Add(o.Id) &&
                    o.StoreId == Id(store) && o.Source is ("player" or "rule") && o.Quantity > 0 &&
                    o.UnitCost == rules.Product(o.ProductId).Cost && o.DueGameTimeMilliseconds > now &&
                    o.DueGameTimeMilliseconds >= due && o.CreatedGameTimeMilliseconds >= 0 &&
                    o.CreatedGameTimeMilliseconds <= now &&
                    o.DueGameTimeMilliseconds - o.CreatedGameTimeMilliseconds == rules.DeliveryDelay, "заказ в пути.");
                due = o.DueGameTimeMilliseconds;
            }
            Require(Free(store) >= 0 && Occupied(store) <= stage.Capacity && (!store.Suspended || store.Queue.Count == 0) &&
                store.Queue.Count <= stage.WaitingPlaces, "склад, резерв или очередь.");
            long arrival = -1;
            foreach (var c in store.Queue)
            {
                Require(c.Id != Guid.Empty && customers.Add(c.Id) && store.Shelves.ContainsKey(c.ProductId) &&
                    c.Quantity is 1 or 2 && c.ArrivedGameTimeMilliseconds >= 0 && c.ArrivedGameTimeMilliseconds >= arrival &&
                    c.ArrivedGameTimeMilliseconds <= now && c.DeadlineGameTimeMilliseconds > now &&
                    c.QuotedPrice >= rules.Product(c.ProductId).Cost && c.QuotedPrice <= rules.MaximumPrice(rules.Product(c.ProductId)), "корзина.");
                arrival = c.ArrivedGameTimeMilliseconds;
            }
            var today = store.Today;
            Require(today.Fee >= 0 && today.OpeningCash >= 0 && today.CostOfGoods >= 0 && today.Revenue >= 0 &&
                today.OneOffCost >= 0 && today.OperatingCost >= 0 && today.Sold >= 0 && today.LostStock >= 0 &&
                today.LostQueue >= 0 && today.Refused >= 0 && (!today.FullDay || today.HadTrading) &&
                today.Requested == (long)today.Sold + today.LostQueue + today.LostStock + store.Queue.Sum(c => c.Quantity), "итог текущей смены.");
        }
        Require(state.Activity.Count <= 100, "размер ленты.");
        long previous = long.MaxValue;
        foreach (var a in state.Activity)
        {
            Require(a.Sequence > 0 && a.Sequence <= state.Kiosk.LastActivitySequence && a.Sequence < previous &&
                a.GameTimeMilliseconds >= 0 && a.GameTimeMilliseconds <= now &&
                (a.StoreId == Home || a.StoreId == Station && state.Station is not null), "порядок ленты.");
            previous = a.Sequence;
        }
    }
}
