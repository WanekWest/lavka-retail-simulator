using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Lavka.Contracts;

namespace Lavka.Domain;

public sealed partial class GameEngine(EconomyConfig config)
{
    private const long Minute = 60_000;
    private const string Home = "home";
    private const string Station = "station";
    private readonly EconomyConfig rules = config ?? throw new ArgumentNullException(nameof(config));

    public GameState Create(Guid saveId, int seed = 4815) => CreateWorld(saveId, seed, false);

    public GameState CreatePreparedNetwork(Guid saveId, int seed = 4815) => CreateWorld(saveId, seed, true);

    private GameState CreateWorld(Guid saveId, int seed, bool prepared)
    {
        if (saveId == Guid.Empty) throw new ArgumentException("Требуется номер мира.", nameof(saveId));
        var world = new GameState { FormatVersion = 2, SaveId = saveId, DeterminismId = saveId, Seed = seed };
        world.Kiosk = NewStore(prepared ? "shop" : "kiosk", 0);
        if (prepared) world.Station = NewStore("branch", 0);
        foreach (var store in Stores(world))
        {
            string source = prepared ? "training" : "opening";
            long capital = prepared ? rules.StartCash + rules.NetworkExpense + rules.NetworkCapital : rules.StartCash;
            Post(world, store, "opening_cash", prepared ? "Учебная стартовая касса" : "Стартовая касса", cash: capital, source: source);
            int room = rules.Stages[store.Stage].Capacity;
            foreach (var product in Products(store))
            {
                int units = prepared ? Math.Min(product.Prior, room) : product.OpeningStock;
                room -= units;
                store.Policies[product.Id].Enabled = prepared;
                Post(world, store, "opening_stock", $"Стартовый запас: {product.Name}", product, units,
                    source: source, unitCost: product.Cost);
            }
        }
        return world;
    }

    private KioskState NewStore(string stage, long now)
    {
        int day = Day(now);
        bool full = now % rules.DayLength == 0;
        var store = new KioskState
        {
            Stage = stage, OpenedDay = day, NextClose = (long)day * rules.DayLength,
            NextSlot = CeilingMinute(now), ReadyAt = now,
            Today = new() { FullDay = full, Fee = rules.Stages[stage].Fee }
        };
        Unlock(store, full ? day : day + 1);
        return store;
    }

    private void Unlock(KioskState store, int learnFromDay)
    {
        foreach (var p in Products(store))
        {
            store.Shelves.TryAdd(p.Id, new ShelfState(0, p.Reference));
            if (!store.Policies.ContainsKey(p.Id))
                store.Policies.Add(p.Id, new LearningState
                {
                    Current = p.Prior * 100, Previous = p.Prior * 100, LearnFromDay = learnFromDay,
                    Coverage = rules.DefaultCoverage, Threshold = RecommendedThreshold(store, p)
                });
        }
    }

    private int RecommendedThreshold(KioskState store, ProductRule product) =>
        Math.Min(rules.Stages[store.Stage].Capacity - 1, (int)(((long)product.Prior + 3) / 4));
    private IReadOnlyList<ProductRule> Products(KioskState store) =>
        store.Stage == "kiosk" ? rules.KioskProducts : rules.Products;
    private static string Id(KioskState store) => store.Stage == "branch" ? Station : Home;
    private static IEnumerable<KioskState> Stores(GameState state)
    {
        yield return state.Kiosk;
        if (state.Station is { } station) yield return station;
    }

    private static KioskState Store(GameState state, string? id) => id switch
    {
        Home => state.Kiosk,
        Station when state.Station is not null => state.Station,
        _ => throw new GameRuleException("unknown_store", "Точка недоступна.")
    };

    private ProductRule Product(KioskState store, string? id) =>
        id is not null && store.Shelves.ContainsKey(id) ? rules.Product(id) :
            throw new GameRuleException("unknown_product", "Этот товар недоступен в выбранной точке.");

    private static long Reserved(KioskState store) => store.Orders.Sum(o => o.UnitCost * o.Quantity);
    private static long Free(KioskState store) => store.Cash - Reserved(store);
    private static int Occupied(KioskState store) => store.Shelves.Values.Sum(s => s.Stock) + store.Orders.Sum(o => o.Quantity);
    private static int Incoming(KioskState store, string id) => store.Orders.Where(o => o.ProductId == id).Sum(o => o.Quantity);
    private static long CeilingMinute(long now) => now % Minute == 0 ? now : now + Minute - now % Minute;
    private int Day(long time) => checked((int)(time / rules.DayLength + 1));
    private static string Rubles(long kopecks) => FormattableString.Invariant($"{kopecks / 100},{kopecks % 100:D2} ₽");

    public OrderPreviewDto PreviewOrder(GameState state, string productId, int quantity) =>
        PreviewOrder(state, Home, productId, quantity);

    public OrderPreviewDto PreviewOrder(GameState state, string storeId, string productId, int quantity)
    {
        var store = Store(state, storeId);
        var p = Product(store, productId);
        long reserved = Reserved(store);
        long freeCash = store.Cash - reserved;
        int space = rules.Stages[store.Stage].Capacity - Occupied(store);
        int maximum = store.Suspended ? 0 : (int)Math.Min(space, freeCash / p.Cost);
        long total = (long)Math.Max(0, quantity) * p.Cost;
        string? reason = null;
        if (store.Suspended) reason = "Торговля приостановлена. Сначала возобновите работу точки.";
        else if (quantity <= 0) reason = "Введите положительное целое количество.";
        else if (quantity > maximum)
        {
            var deficits = new List<string>(2);
            if (quantity > space) deficits.Add($"мест на складе: {quantity - space}");
            if (total > freeCash) deficits.Add($"денег в кассе: {Rubles(total - freeCash)}");
            reason = $"Не хватает {string.Join(", ", deficits)}.";
        }
        bool allowed = reason is null;
        return new(p.Id, quantity, maximum, p.Cost, total, allowed ? reserved + total : reserved,
            allowed ? freeCash - total : freeCash, allowed ? space - quantity : space,
            state.GameTimeMilliseconds + rules.DeliveryDelay, allowed, reason);
    }

    public Guid PlaceOrder(GameState state, string productId, int quantity, Guid orderId) =>
        PlaceOrder(state, Home, productId, quantity, orderId);

    public Guid PlaceOrder(GameState state, string storeId, string productId, int quantity, Guid orderId)
    {
        var preview = PreviewOrder(state, storeId, productId, quantity);
        if (!preview.CanOrder)
        {
            string code = Store(state, storeId).Suspended ? "trading_suspended" : quantity <= 0 ? "invalid_quantity" : "order_limit";
            throw new GameRuleException(code, preview.LimitingReason!, preview.MaximumQuantity);
        }
        if (orderId == Guid.Empty) throw new GameRuleException("invalid_order_id", "Требуется номер заказа.");
        if (Stores(state).Any(s => s.Orders.Any(o => o.Id == orderId)))
            throw new GameRuleException("duplicate_order", "Такой заказ уже находится в пути.");
        state.Apply(work => Order(work, Store(work, storeId), rules.Product(productId), quantity, orderId, "player"));
        return orderId;
    }

    private void Order(GameState state, KioskState store, ProductRule p, int quantity, Guid id, string source)
    {
        long now = state.GameTimeMilliseconds;
        store.Orders.Add(new(id, p.Id, p.Name, quantity, p.Cost, now + rules.DeliveryDelay, source, Id(store), now));
        string who = source == "player" ? "игрока" : "правила";
        Post(state, store, "order", $"Заказ {who}: {p.Name}, {quantity} шт.", p, related: id,
            activityQuantity: quantity, unitCost: p.Cost, source: source);
    }

    public void ChangePrice(GameState state, string productId, long price) => ChangePrice(state, Home, productId, price);

    public void ChangePrice(GameState state, string storeId, string productId, long price)
    {
        var p = Product(Store(state, storeId), productId);
        if (price < p.Cost || price > rules.MaximumPrice(p))
            throw new GameRuleException("price_range", "Цена выходит за допустимые границы.");
        state.Apply(work =>
        {
            var store = Store(work, storeId);
            store.Shelves[p.Id] = store.Shelves[p.Id] with { Price = price };
            Activity(work, store, "price_change", p.Id, 0, $"Новый ценник: {p.Name}, {Rubles(price)}.");
        });
    }

    public StoreDto SnapshotStore(GameState state) => SnapshotStore(state, state.Kiosk);

    public IReadOnlyList<StoreDto> SnapshotStores(GameState state) => Stores(state).Select(s => SnapshotStore(state, s)).ToArray();

    private StoreDto SnapshotStore(GameState state, KioskState store)
    {
        var stage = rules.Stages[store.Stage];
        long reserved = Reserved(store);
        string id = Id(store);
        var products = Products(store).Select(p =>
        {
            var shelf = store.Shelves[p.Id];
            var policy = store.Policies[p.Id];
            var forecast = new ForecastDto(p.Prior * 100, policy.Current, policy.Previous, policy.Version,
                policy.SampleDays, policy.LearnFromDay, policy.LastSampleDay, policy.LastObserved,
                policy.Accepted, policy.Refused,
                $"({rules.OldWeight} × прежние сотые + {rules.ObservedWeight} × 100 × спрос + {rules.Divisor / 2}) div {rules.Divisor}");
            var rule = new ReorderRuleDto(policy.Enabled, policy.Threshold, policy.Coverage,
                RecommendedThreshold(store, p), Target(policy), policy.LastDecision);
            return new ProductDto(p.Id, p.Name, p.Cost, p.Reference, shelf.Price, shelf.Stock, Incoming(store, p.Id),
                PreviewOrder(state, id, p.Id, 1).MaximumQuantity, true, p.Stage, rule, forecast, Acceptance(p, shelf.Price));
        }).ToArray();
        var d = store.Today;
        var day = new DayMetricsDto(Day(state.GameTimeMilliseconds), d.OpeningCash, d.Revenue, d.CostOfGoods,
            d.OperatingCost, d.OneOffCost, d.Profit, d.Sold, d.Requested, d.LostStock, d.LostQueue, d.Refused, d.FullDay);
        return new(id, id == Home ? "У дома" : "У вокзала", store.Stage, store.Cash, reserved, store.Cash - reserved,
            store.Debt, store.Suspended, stage.Capacity, Occupied(store), store.Revenue, store.Profit, store.Sold,
            store.Requested, store.LostStock, store.LostQueue, store.PriceRefused, products, store.Orders.ToArray(),
            store.Queue.ToArray(), stage.WaitingPlaces, day, Recovery(state, store), Limits(state, store),
            store.CompletedDays, store.ProfitableShopDays, stage.Fee, d.HadTrading ? d.Fee : 0, store.OpenedDay);
    }

    private static int Target(LearningState policy) => Math.Max(policy.Threshold + 1,
        checked((int)(((long)policy.Current * policy.Coverage + 9_999) / 10_000)));

    private static Guid StableId(Guid id, string kind, long index)
    {
        string key = FormattableString.Invariant($"{id:N}/{kind}/{index}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    private static int Draw(int seed, string store, long minute, string channel, int limit)
    {
        string key = FormattableString.Invariant($"{seed}/{store}/{minute}/{channel}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return (int)(BinaryPrimitives.ReadUInt64BigEndian(hash) % (ulong)limit);
    }

    private static void Activity(GameState state, KioskState store, string type, string? productId, int quantity, string message)
    {
        long sequence = ++state.Kiosk.LastActivitySequence;
        state.Activity.Insert(0, new(sequence, type, state.GameTimeMilliseconds, Id(store), productId, quantity, message));
        if (state.Activity.Count > 100) state.Activity.RemoveAt(100);
    }

    private void Post(GameState state, KioskState store, string type, string description, ProductRule? product = null,
        int units = 0, long cash = 0, long revenue = 0, long profit = 0, long debt = 0, Guid? related = null,
        int? tradingDay = null, int? activityQuantity = null, long unitPrice = 0, long unitCost = 0,
        long wallet = 0, string source = "simulation")
    {
        store.Cash += cash;
        store.Debt += debt;
        store.Revenue += revenue;
        store.Profit += profit;
        state.Wallet += wallet;
        if (store.Debt < 0 || store.Cash < 0 || state.Wallet < 0) throw new InvalidOperationException("Отрицательный баланс.");
        var d = store.Today;
        if (type == "sale")
        {
            d.Revenue += revenue;
            d.CostOfGoods += revenue - profit;
            d.Sold -= units;
            store.Sold -= units;
        }
        else if (type == "operating_expense") d.OperatingCost -= profit;
        else if (type is "upgrade" or "branch-setup") d.OneOffCost -= profit;
        int? stock = null;
        if (product is not null)
        {
            var shelf = store.Shelves[product.Id];
            stock = shelf.Stock + units;
            if (stock < 0) throw new InvalidOperationException("Отрицательный остаток.");
            store.Shelves[product.Id] = shelf with { Stock = stock.Value };
        }
        long sequence = ++state.LastOperationSequence;
        state.PendingOperations.Add(new(sequence, StableId(state.DeterminismId, "operation", sequence), type,
            state.GameTimeMilliseconds, tradingDay ?? Day(state.GameTimeMilliseconds), Id(store), product?.Id,
            product?.Name, units, cash, revenue, profit, debt, store.Cash, stock, related, description,
            unitPrice, unitCost, wallet, state.Wallet, source, type == "order" ? activityQuantity ?? 0 : 0));
        Activity(state, store, type, product?.Id, activityQuantity ?? units, description);
    }
}
