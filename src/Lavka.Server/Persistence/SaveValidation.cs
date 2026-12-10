using System.Text.Json;
using Lavka.Domain;
using Lavka.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server.Persistence;

internal static class SaveValidation
{
    // System.Text.Json can silently apply property initializers to missing values.
    // A v1 save requires its full stored shape, including nulls and the day phase.
    internal static void CheckShape(string world, string clock)
    {
        using var worldDoc = JsonDocument.Parse(world);
        using var clockDoc = JsonDocument.Parse(clock);
        var root = worldDoc.RootElement;
        Require(root, "saveId", "seed", "gameTimeMilliseconds", "lastOperationSequence", "kiosk", "activity");
        var kiosk = root.GetProperty("kiosk");
        Require(kiosk, "cash", "debt", "revenue", "profit", "suspended", "sold", "requested",
            "lostStock", "lostQueue", "priceRefused", "readyAt", "nextSlot", "nextClose",
            "lastActivitySequence", "shelves", "orders", "queue");
        foreach (var shelf in kiosk.GetProperty("shelves").EnumerateObject())
            Require(shelf.Value, "stock", "price");
        foreach (var order in kiosk.GetProperty("orders").EnumerateArray())
            Require(order, "id", "productId", "productName", "quantity", "unitCost", "dueGameTimeMilliseconds");
        foreach (var buyer in kiosk.GetProperty("queue").EnumerateArray())
            Require(buyer, "id", "productId", "quantity", "quotedPrice", "arrivedGameTimeMilliseconds",
                "deadlineGameTimeMilliseconds");
        var meta = clockDoc.RootElement;
        Require(meta, "epoch", "revision", "commandVersion", "speed", "coveredUtcMs",
            "seenPlayer", "leases", "away", "returns");
        if (meta.GetProperty("away") is { ValueKind: not JsonValueKind.Null } absence)
            Require(absence, "startedUtcMs", "creditedMs", "startedAtGameMs", "cashAtStart",
                "revenueAtStart", "soldAtStart", "wasPaused");
        foreach (var summary in meta.GetProperty("returns").EnumerateArray())
            Require(summary, "id", "startedAtUtc", "returnedAtUtc", "absentWallMilliseconds",
                "creditedWallMilliseconds", "omittedWallMilliseconds", "advancedGameMilliseconds",
                "cashChange", "revenueChange", "soldUnits", "wasPaused");
    }

    private static void Require(JsonElement element, params string[] keys)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            keys.Any(key => !element.TryGetProperty(key, out _)))
            throw new InvalidDataException("Сохранение повреждено: отсутствует обязательная часть состояния.");
    }

    internal static void CheckCompleteJson(string stored, string normalized)
    {
        using var data = JsonDocument.Parse(stored);
        using var expected = JsonDocument.Parse(normalized);
        Compare(data.RootElement, expected.RootElement);
        static void Compare(JsonElement actual, JsonElement expected)
        {
            if (actual.ValueKind != expected.ValueKind)
                throw new InvalidDataException("Сохранение повреждено: тип значения.");
            if (expected.ValueKind == JsonValueKind.Object)
                foreach (var property in expected.EnumerateObject())
                {
                    if (!actual.TryGetProperty(property.Name, out var value))
                        throw new InvalidDataException("Сохранение повреждено: отсутствует поле " + property.Name);
                    Compare(value, property.Value);
                }
            if (expected.ValueKind == JsonValueKind.Array)
            {
                if (actual.GetArrayLength() != expected.GetArrayLength()) throw new InvalidDataException("Сохранение повреждено.");
                for (var i = 0; i < expected.GetArrayLength(); i++) Compare(actual[i], expected[i]);
            }
        }
    }

    private sealed class DayLedger
    {
        public long CashChange, Revenue, CostOfGoods, OperatingCost, OneOffCost, Profit;
        public int Sold;
    }

    private static InvalidDataException Invalid(string field) =>
        new("Сохранение повреждено: расходится " + field + ".");

    internal static async Task CheckConsistencyAsync(Session session, GameDatabase db, GameEngine engine,
        CancellationToken ct, bool legacy)
    {
        var w = session.World; var c = session.Clock;
        if (w.SaveId == Guid.Empty || w.GameTimeMilliseconds < 0 || c.Epoch == Guid.Empty ||
            c.Speed is not (0 or 1 or 2 or 4) || c.Revision <= c.CommandVersion || c.CommandVersion < 0 ||
            c.Leases is null || c.Returns is null || (c.Away is { } away && (c.Leases.Count > 0 ||
                away.CreditedMs is < 0 or > GameClock.MaxAbsenceMs || away.StartedUtcMs > c.CoveredUtcMs)))
            throw new InvalidDataException("Сохранение повреждено: часы или границы отсутствия.");
        _ = DateTimeOffset.FromUnixTimeMilliseconds(c.CoveredUtcMs);
        var meta = await db.Ledger.GroupBy(_ => 1).Select(g => new { Rows = g.LongCount(), Last = g.Max(x => x.Sequence) })
            .SingleOrDefaultAsync(ct);
        if (meta is null || meta.Last != w.LastOperationSequence || meta.Rows != meta.Last ||
            await db.Receipts.LongCountAsync(r => r.Epoch == c.Epoch && r.Status == 200, ct) != c.CommandVersion)
            throw new InvalidDataException("Сохранение повреждено: несогласованные курсоры.");
        var cash = new Dictionary<string, long>(); var profit = new Dictionary<string, long>();
        var revenue = new Dictionary<string, long>(); var debt = new Dictionary<string, long>();
        var inventory = new Dictionary<(string, string), int>();
        var openOrders = new Dictionary<Guid, OperationDto>();
        var days = new Dictionary<(string Site, int Day), DayLedger>();
        long wallet = 0, withdrawn = 0, redeposited = 0;
        long? upgradeAt = null;
        await foreach (var json in db.Ledger.AsNoTracking().OrderBy(r => r.Sequence).Select(r => r.Details)
                           .AsAsyncEnumerable().WithCancellation(ct))
        {
            var row = History.Decode<OperationDto>(json); var site = row.StoreId;
            cash[site] = checked(cash.GetValueOrDefault(site) + row.CashDelta);
            profit[site] = checked(profit.GetValueOrDefault(site) + row.ProfitDelta);
            revenue[site] = checked(revenue.GetValueOrDefault(site) + row.RevenueDelta);
            debt[site] = checked(debt.GetValueOrDefault(site) + row.DebtDelta);
            wallet = checked(wallet + row.WalletDelta);
            if (row.WalletAfter != wallet) throw Invalid("остаток кошелька");
            if (row.Type == "withdrawal") withdrawn += row.WalletDelta;
            if (row.Type == "owner-contribution") redeposited -= row.WalletDelta;
            switch (row.Type)
            {
                case "order":
                    if (row.RelatedId is not Guid orderId || !openOrders.TryAdd(orderId, row)
                        || ((row.Source is "player" or "rule") && row.OrderedQuantity <= 0))
                        throw Invalid("идентификатор заказа в журнале");
                    break;
                case "delivery":
                    if (row.RelatedId is not Guid delivery || !openOrders.Remove(delivery, out var order)
                        || order.StoreId != site || order.ProductId != row.ProductId
                        || (order.OrderedQuantity > 0 && row.QuantityDelta != order.OrderedQuantity))
                        throw Invalid("связь поставки с заказом");
                    break;
                case "upgrade":
                    if (site != "home" || upgradeAt.HasValue) throw Invalid("стадия магазина");
                    upgradeAt = row.GameTimeMilliseconds;
                    break;
            }
            if (!days.TryGetValue((site,row.TradingDay), out var day))
                days[(site,row.TradingDay)] = day = new();
            day.CashChange += row.CashDelta;
            day.Revenue += row.RevenueDelta;
            day.Profit += row.ProfitDelta;
            if (row.Type == "operating_expense") day.OperatingCost -= row.ProfitDelta;
            if (row.Type is "upgrade" or "branch-setup") day.OneOffCost -= row.ProfitDelta;
            if (row.Type == "sale")
            {
                day.CostOfGoods += row.RevenueDelta - row.ProfitDelta;
                day.Sold -= row.QuantityDelta;
            }
            if (row.ProductId is { } sku) inventory[(site, sku)] = checked(inventory.GetValueOrDefault((site, sku)) + row.QuantityDelta);
        }
        // Historical v0.1 order rows did not include the requested quantity.
        var stores = new List<(string Site, KioskState Store)> { ("home", w.Kiosk) };
        if (w.Station is { } station) stores.Add(("station", station));
        foreach (var (site, store) in stores)
        foreach (var order in store.Orders)
        {
            if (!openOrders.Remove(order.Id, out var placed) || placed.StoreId != site ||
                placed.ProductId != order.ProductId || placed.ProductName != order.ProductName || order.Quantity <= 0)
                throw Invalid("реестр открытых заказов");
            var preview = engine.PreviewOrder(w, site, order.ProductId, 1);
            long delay = preview.DueGameTimeMilliseconds - w.GameTimeMilliseconds;
            if (order.UnitCost != preview.UnitCost || (!legacy && placed.GameTimeMilliseconds != order.CreatedGameTimeMilliseconds)
                || order.DueGameTimeMilliseconds != placed.GameTimeMilliseconds + delay
                || (placed.OrderedQuantity > 0 && (placed.OrderedQuantity != order.Quantity || placed.Source != order.Source
                    || placed.UnitCost != order.UnitCost))
                || (placed.OrderedQuantity == 0 && order.Source != "player"))
                throw Invalid("условия открытого заказа");
        }
        if (openOrders.Count != 0) throw Invalid("число открытых заказов");
        if (legacy)
        {
            if (w.Kiosk.Cash != cash.GetValueOrDefault("home") || w.Kiosk.Profit != profit.GetValueOrDefault("home") ||
                w.Kiosk.Revenue != revenue.GetValueOrDefault("home") || w.Kiosk.Debt != debt.GetValueOrDefault("home") ||
                w.Kiosk.Shelves.Any(p => p.Value.Stock != inventory.GetValueOrDefault(("home", p.Key))))
                throw new InvalidDataException("Сохранение повреждено: расхождение кассы или склада.");
            return;
        }
        if (w.TotalWithdrawn != withdrawn || w.TotalRedeposited != redeposited || w.Kiosk.ShopUpgradeAt != upgradeAt)
            throw Invalid("история владельца или расширения");
        await CheckDaysAsync(w, db, stores, days, ct);
        foreach (var store in engine.SnapshotStores(w))
            if (store.Cash != cash.GetValueOrDefault(store.Id) || store.Revenue != revenue.GetValueOrDefault(store.Id)
                || store.Profit != profit.GetValueOrDefault(store.Id) || store.Debt != debt.GetValueOrDefault(store.Id)
                || store.Products.Any(p => p.Stock != inventory.GetValueOrDefault((store.Id,p.Id))))
                throw new InvalidDataException("Сохранение повреждено: расходятся журнал и остатки.");
        // History is the indexed report projection; verify it against the original immutable
        // payload as records (legacy JSON may omit the newer optional fields).
        var projection = db.Ledger.AsNoTracking().Join(
            db.History.AsNoTracking().Where(h => h.Scope == Guid.Empty && h.Stream == "op"),
            ledger => ledger.Sequence, history => history.Seq, (ledger, history) => new { ledger.Details, History = history });
        long indexed = 0;
        await foreach (var pair in projection.AsAsyncEnumerable().WithCancellation(ct))
        {
            var op = History.Decode<OperationDto>(pair.Details);
            var index = pair.History;
            indexed++;
            if (op != History.Decode<OperationDto>(index.Json) || index.Cash != op.CashDelta ||
                index.Revenue != op.RevenueDelta || index.Profit != op.ProfitDelta || index.Site != op.StoreId ||
                index.Day != op.TradingDay || index.Kind != op.Type || index.Sku != op.ProductId || index.Related != op.RelatedId)
                throw new InvalidDataException("Сохранение повреждено: индекс отчётов расходится с проводкой.");
        }
        foreach (var (stream, sequence) in new[] { ("rule", w.LastRuleSequence), ("demand", w.LastDemandSequence),
                                                   ("forecast", w.LastForecastSequence) })
        {
            var check = await db.History.Where(h => h.Scope == Guid.Empty && h.Stream == stream)
                .GroupBy(_ => 1).Select(g => new { Count = g.LongCount(), Last = g.Max(h => h.Seq) })
                .SingleOrDefaultAsync(ct);
            if ((check?.Count ?? 0) != sequence || (check?.Last ?? 0) != sequence)
                throw new InvalidDataException("Сохранение повреждено: курсор истории " + stream);
        }
        if (indexed != meta.Rows || wallet != engine.SnapshotWallet(w).Balance ||
            await db.History.LongCountAsync(x => x.Scope == Guid.Empty && x.Stream == "op", ct) != meta.Rows)
            throw new InvalidDataException("Сохранение повреждено: расхождение кошелька или индекса журнала.");
    }
    private static async Task CheckDaysAsync(GameState world, GameDatabase db,
        List<(string Site, KioskState Store)> stores, Dictionary<(string Site, int Day), DayLedger> ledger,
        CancellationToken ct)
    {
        const long dayLength = 43_200_000;
        int currentDay = checked((int)(world.GameTimeMilliseconds / dayLength) + 1);
        int firstDetailedDay = checked((int)(world.DetailedDemandSinceGameMilliseconds / dayLength) + 1);
        var rows = new Dictionary<(string, int), HistoryRow>();
        await foreach (var row in db.History.AsNoTracking().Where(h => h.Scope == Guid.Empty && h.Stream == "day")
            .AsAsyncEnumerable().WithCancellation(ct))
            if (!rows.TryAdd((row.Site, row.Day), row)) throw Invalid("уникальность закрытой смены");
        foreach (var (site, store) in stores)
        {
            var first = Math.Max(firstDetailedDay, store.OpenedDay);
            long opening = ledger.Where(p => p.Key.Site == site && p.Key.Day < first).Sum(p => p.Value.CashChange);
            for (int day = first; day < currentDay; day++)
            {
                if (!rows.Remove((site,day), out var row)) throw Invalid("наличие закрытой смены");
                var totals = ledger.GetValueOrDefault((site,day)) ?? new();
                var end = checked(opening + totals.CashChange);
                var result = History.Decode<DayResultDto>(row.Json);
                if (row.Seq != 2L * day + (site == "home" ? 0 : 1) || row.TimeMs != day * dayLength ||
                    result.TradingDay != day || result.StoreId != site || result.OpeningCash != opening ||
                    result.ClosingCash != end || result.Revenue != totals.Revenue || result.Profit != totals.Profit ||
                    result.CostOfGoods != totals.CostOfGoods || result.OperatingCost != totals.OperatingCost ||
                    result.OneOffCost != totals.OneOffCost || result.SoldUnits != totals.Sold)
                    throw Invalid("итог закрытой смены");
                opening = end;
            }
        }
        if (rows.Count != 0) throw Invalid("период закрытых смен");
    }

}
