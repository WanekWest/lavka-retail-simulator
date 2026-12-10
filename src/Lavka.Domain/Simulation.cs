using Lavka.Contracts;

namespace Lavka.Domain;

public sealed partial class GameEngine
{
    public void AdvanceTo(GameState state, long targetGameMilliseconds)
    {
        if (targetGameMilliseconds < state.GameTimeMilliseconds)
            throw new GameRuleException("time_reversal", "Игровое время не может идти назад.");
        if (targetGameMilliseconds == state.GameTimeMilliseconds) return;
        _ = Day(targetGameMilliseconds);
        state.Apply(work => Advance(work, targetGameMilliseconds));
    }

    private void Advance(GameState world, long target)
    {
        var stores = Stores(world).ToArray();
        var active = new List<KioskState>(stores.Length);
        while (true)
        {
            long next = long.MaxValue;
            foreach (var s in stores)
            {
                next = Math.Min(next, s.NextClose);
                if (!s.Suspended) next = Math.Min(next, s.NextSlot);
                if (s.Orders.Count > 0) next = Math.Min(next, s.Orders[0].DueGameTimeMilliseconds);
                if (s.WorkDue is long due) next = Math.Min(next, due);
            }
            if (next > target) break;
            world.GameTimeMilliseconds = next;
            foreach (var s in stores)
                if (s.NextClose == next) Close(world, s);
            foreach (var s in stores)
            {
                while (s.Orders.Count > 0 && s.Orders[0].DueGameTimeMilliseconds == next)
                {
                    var order = s.Orders[0];
                    s.Orders.RemoveAt(0);
                    var p = rules.Product(order.ProductId);
                    Post(world, s, "delivery", $"Поставка: {p.Name}, {order.Quantity} шт.", p,
                        order.Quantity, cash: -order.UnitCost * order.Quantity, related: order.Id,
                        unitCost: order.UnitCost, source: order.Source);
                }
            }
            foreach (var s in stores)
            {
                if (s.WorkDue == next)
                {
                    Post(world, s, "external-contribution", "Подработка владельца завершена",
                        cash: rules.WorkContribution, related: s.WorkId, source: "outside-work");
                    Settle(world, s, related: s.WorkId);
                    s.WorkDue = null;
                    s.WorkId = null;
                }
            }
            // The morning slot is still available for a player command at exactly 08:00.
            if (next == target && next % rules.DayLength == 0) break;
            active.Clear();
            foreach (var store in stores)
                if (!store.Suspended && store.NextSlot == next) active.Add(store);
            if (active.Count == 0) continue;

            // Each phase completes across home and station before the next phase starts.
            foreach (var store in active) ExpireWaiting(world, store);
            long minute = next / Minute;
            long slot = minute % rules.DayMinutes;
            var traffic = rules.Traffic.First(period => slot < period.End);
            foreach (var store in active)
                if (Draw(world.Seed, Id(store), minute, "entry", 10_000) < (long)rules.Stages[store.Stage].ArrivalRate * traffic.Percent)
                    Arrive(world, store, minute);
            foreach (var store in active) Serve(world, store);
            if (slot % rules.RuleInterval == 0)
                foreach (var store in active) CheckRules(world, store);
            foreach (var store in active)
            {
                store.PendingStartSlot = null;
                store.NextSlot += Minute;
            }
        }
        world.GameTimeMilliseconds = target;
    }

    private void Close(GameState world, KioskState store)
    {
        long now = world.GameTimeMilliseconds;
        int day = Day(now - 1);
        var today = store.Today;
        foreach (var customer in store.Queue)
            LoseQueue(world, store, customer, "closing", "closing_queue", "Покупатель ушёл при закрытии смены.");
        store.Queue.Clear();
        store.ReadyAt = now;
        if (today.HadTrading)
        {
            Post(world, store, "operating_expense", "Начислен тариф за смену", profit: -today.Fee,
                debt: today.Fee, tradingDay: day);
            Settle(world, store, tradingDay: day);
            store.CompletedDays++;
            if (store.Stage == "shop" && today.FullDay && today.Profit > 0) store.ProfitableShopDays++;
        }
        store.Suspended |= store.Debt > 0;
        foreach (var p in Products(store))
        {
            var policy = store.Policies[p.Id];
            if (policy.LastClosedDay >= day) throw new InvalidOperationException("Повторное закрытие смены.");
            if (today.FullDay && today.HadTrading && day >= policy.LearnFromDay)
            {
                int previous = policy.Current;
                long weighted = (long)rules.OldWeight * previous + (long)rules.ObservedWeight * 100 * policy.Accepted;
                policy.Current = checked((int)((weighted + rules.Divisor / 2) / rules.Divisor));
                policy.Previous = previous;
                policy.SampleDays++;
                policy.Version++;
                policy.LastSampleDay = day;
                policy.LastObserved = policy.Accepted;
                ForecastChange(world, store, p, "sample", previous, policy.Accepted, day);
            }
            policy.LastClosedDay = day;
            policy.Accepted = 0;
            policy.Refused = 0;
        }
        world.PendingDayResults.Add(new(day, Id(store), store.Stage, today.OpeningCash, store.Cash,
            today.Revenue, today.CostOfGoods, today.OperatingCost, today.OneOffCost, today.Profit, today.Sold,
            today.Requested, today.LostStock, today.LostQueue, today.Refused, today.FullDay, today.HadTrading));
        store.NextSlot = now;
        store.NextClose = now + rules.DayLength;
        store.Today = new()
        {
            OpeningCash = store.Cash, Fee = rules.Stages[store.Stage].Fee,
            FullDay = !store.Suspended, HadTrading = !store.Suspended
        };
    }

    private void ForecastChange(GameState world, KioskState store, ProductRule p, string type, int previous, int? observed, int day)
    {
        var policy = store.Policies[p.Id];
        long sequence = ++world.LastForecastSequence;
        world.PendingForecastChanges.Add(new(sequence, StableId(world.DeterminismId, "forecast", sequence),
            world.GameTimeMilliseconds, day, Id(store), p.Id, type, policy.Version, previous,
            policy.Current, observed, policy.SampleDays, policy.LearnFromDay));
    }

    private static void ExpireWaiting(GameState world, KioskState store)
    {
        long now = world.GameTimeMilliseconds;
        for (int index = 0; index < store.Queue.Count;)
        {
            var waiting = store.Queue[index];
            if (waiting.DeadlineGameTimeMilliseconds > now) { index++; continue; }
            LoseQueue(world, store, waiting, "patience", "patience_expired", "Покупатель не дождался обслуживания.");
            store.Queue.RemoveAt(index);
        }
    }

    private void Serve(GameState world, KioskState store)
    {
        long now = world.GameTimeMilliseconds;
        if (store.Queue.Count > 0 && now >= store.ReadyAt)
        {
            var customer = store.Queue[0];
            store.Queue.RemoveAt(0);
            var p = rules.Product(customer.ProductId);
            int sold = Math.Min(customer.Quantity, store.Shelves[p.Id].Stock);
            if (sold > 0)
            {
                long revenue = customer.QuotedPrice * sold;
                Post(world, store, "sale", $"Продажа: {p.Name}, {sold} шт.", p, -sold, revenue, revenue,
                    (customer.QuotedPrice - p.Cost) * sold, related: customer.Id, activityQuantity: sold,
                    unitPrice: customer.QuotedPrice, unitCost: p.Cost);
                Demand(world, store, customer, "sold", sold);
            }
            int shortfall = customer.Quantity - sold;
            if (shortfall > 0)
            {
                store.LostStock += shortfall;
                store.Today.LostStock += shortfall;
                Demand(world, store, customer, "stockout", shortfall);
                Activity(world, store, "stockout", p.Id, shortfall, $"Не хватило на полке: {p.Name}, {shortfall} шт.");
            }
            store.ReadyAt = now + rules.Stages[store.Stage].ServiceInterval;
        }
    }

    private int Acceptance(ProductRule p, long price)
    {
        Int128 numerator = ((Int128)price - p.Reference) * p.Elasticity * 100;
        Int128 magnitude = (Int128.Abs(numerator) + p.Reference / 2) / p.Reference;
        Int128 probability = rules.ReferenceAcceptance * 100 - (numerator < 0 ? -magnitude : magnitude);
        return (int)Int128.Clamp(probability, rules.MinAcceptance * 100, rules.MaxAcceptance * 100);
    }

    private void Arrive(GameState world, KioskState store, long minute)
    {
        string id = Id(store);
        var products = Products(store);
        int ticket = Draw(world.Seed, id, minute, "sku", products.Sum(p => p.Weight));
        var p = products[0];
        foreach (var item in products)
        {
            p = item;
            ticket -= item.Weight;
            if (ticket < 0) break;
        }
        int qty = Draw(world.Seed, id, minute, "basket", 100) < rules.DoubleBasketPercent ? 2 : 1;
        long quote = store.Shelves[p.Id].Price;
        long now = world.GameTimeMilliseconds;
        var stage = rules.Stages[store.Stage];
        var customer = new CustomerDto(StableId(world.DeterminismId, id == Home ? "customer" : "station/customer", minute),
            p.Id, qty, quote, now, now + stage.Patience);
        var policy = store.Policies[p.Id];
        if (Draw(world.Seed, id, minute, "accept", 10_000) >= Acceptance(p, quote))
        {
            store.PriceRefused += qty;
            store.Today.Refused += qty;
            policy.Refused += qty;
            Demand(world, store, customer, "price-refused", qty);
            Activity(world, store, "price_refused", p.Id, qty, $"Покупатель отказался из-за цены: {p.Name}.");
            return;
        }
        store.Requested += qty;
        store.Today.Requested += qty;
        policy.Accepted += qty;
        Demand(world, store, customer, "accepted", qty);
        if (store.Queue.Count >= stage.WaitingPlaces)
            LoseQueue(world, store, customer, "queue-full", "queue_full", "Покупатель ушёл: очередь заполнена.");
        else
        {
            store.Queue.Add(customer);
            Activity(world, store, "arrival", p.Id, qty, $"Покупатель просит: {p.Name}, {qty} шт.");
        }
    }

    private static void Demand(GameState world, KioskState store, CustomerDto customer, string type, int qty)
    {
        world.PendingDemandEvents.Add(new(++world.LastDemandSequence, customer.Id, Id(store), customer.ProductId,
            customer.ArrivedGameTimeMilliseconds, world.GameTimeMilliseconds, type, qty));
    }

    private static void LoseQueue(GameState world, KioskState store, CustomerDto customer, string outcome, string type, string message)
    {
        store.LostQueue += customer.Quantity;
        store.Today.LostQueue += customer.Quantity;
        Demand(world, store, customer, outcome, customer.Quantity);
        Activity(world, store, type, customer.ProductId, customer.Quantity, message);
    }

    private void CheckRules(GameState world, KioskState store)
    {
        foreach (var p in Products(store))
        {
            var policy = store.Policies[p.Id];
            if (!policy.Enabled) continue;
            int target = Target(policy);
            int stock = store.Shelves[p.Id].Stock;
            int incoming = Incoming(store, p.Id);
            int position = stock + incoming;
            int desired = position <= policy.Threshold ? target - position : 0;
            int room = rules.Stages[store.Stage].Capacity - Occupied(store);
            int budget = (int)Math.Min(int.MaxValue, Free(store) / p.Cost);
            int ordered = Math.Min(desired, Math.Min(room, budget));
            string reason = desired == 0 ? "Запас выше порога." : ordered == desired ? "Заказ до цели." :
                room < desired && budget < desired ? "Ограничивают склад и деньги." :
                room < desired ? "Недостаточно свободных мест." : "Недостаточно свободных денег.";
            long sequence = ++world.LastRuleSequence;
            Guid? order = null;
            if (ordered > 0)
            {
                order = StableId(world.DeterminismId, "rule-order", sequence);
                Order(world, store, p, ordered, order.Value, "rule");
            }
            var decision = new RuleDecisionDto(sequence, StableId(world.DeterminismId, "decision", sequence),
                world.GameTimeMilliseconds, Day(world.GameTimeMilliseconds), Id(store), p.Id, policy.Version,
                policy.Current, policy.Threshold, policy.Coverage, target, stock, incoming, desired, ordered,
                room, budget, reason, order);
            policy.LastDecision = decision;
            world.PendingRuleDecisions.Add(decision);
        }
    }
}
