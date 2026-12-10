using System.Text.Json;
using Lavka.Contracts;
using Lavka.Domain;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server.Persistence;

internal static class History
{
    internal static string Encode<T>(T item) => JsonSerializer.Serialize(item, GameSession.Json);
    internal static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, GameSession.Json)
        ?? throw new InvalidDataException("Повреждена запись журнала.");
    internal static HistoryRow Operation(Guid scope, OperationDto op) => new()
    {
        Scope = scope, Stream = "op", Seq = op.Sequence, Site = op.StoreId, Sku = op.ProductId,
        Day = op.TradingDay, TimeMs = op.GameTimeMilliseconds, CreatedMs = op.GameTimeMilliseconds,
        Kind = op.Type, Related = op.RelatedId, Cash = op.CashDelta, Revenue = op.RevenueDelta, Profit = op.ProfitDelta,
        SearchText = $"{op.Type} {op.ProductId} {op.ProductName} {op.Description} {op.RelatedId}".ToLowerInvariant(), Json = Encode(op)
    };

    internal static void Append(GameDatabase db, Guid scope, GameState w)
    {
        db.History.AddRange(w.PendingOperations.Select(o => Operation(scope, o)));
        db.History.AddRange(w.PendingDemandEvents.Select(e => new HistoryRow
        {
            Scope = scope, Stream = "demand", Seq = e.Sequence, Site = e.StoreId, Sku = e.ProductId,
            TimeMs = e.EventGameTimeMilliseconds, CreatedMs = e.CreatedGameTimeMilliseconds,
            Day = checked((int)(e.CreatedGameTimeMilliseconds / 43_200_000) + 1),
            Kind = e.Type, Related = e.BasketId, Json = Encode(e)
        }));
        db.History.AddRange(w.PendingRuleDecisions.Select(e => new HistoryRow
        {
            Scope = scope, Stream = "rule", Seq = e.Sequence, Site = e.StoreId, Sku = e.ProductId,
            TimeMs = e.GameTimeMilliseconds, Day = e.TradingDay, Kind = e.Reason, Related = e.OrderId, Json = Encode(e)
        }));
        db.History.AddRange(w.PendingForecastChanges.Select(e => new HistoryRow
        {
            Scope = scope, Stream = "forecast", Seq = e.Sequence, Site = e.StoreId, Sku = e.ProductId,
            TimeMs = e.GameTimeMilliseconds, Day = e.TradingDay, Kind = e.Type, Json = Encode(e)
        }));
        db.History.AddRange(w.PendingDayResults.Select(e => new HistoryRow
        {
            Scope = scope, Stream = "day", Seq = checked((long)e.TradingDay * 2 + (e.StoreId == "home" ? 0 : 1)),
            Site = e.StoreId, Day = e.TradingDay, TimeMs = e.TradingDay * 43_200_000L, Json = Encode(e)
        }));
    }

    internal static void Clear(GameState w)
    {
        w.PendingOperations.Clear(); w.PendingDemandEvents.Clear(); w.PendingRuleDecisions.Clear();
        w.PendingForecastChanges.Clear(); w.PendingDayResults.Clear();
    }

    internal static Task<int> CopyScope(GameDatabase db, Guid from, Guid to, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO History (Scope, Stream, Seq, Site, Sku, Day, TimeMs, CreatedMs, Kind, Related, Cash, Revenue, Profit, SearchText, Json)
            SELECT {to}, Stream, Seq, Site, Sku, Day, TimeMs, CreatedMs, Kind, Related, Cash, Revenue, Profit, SearchText, Json
            FROM History WHERE Scope={from}
            """, ct);
}
