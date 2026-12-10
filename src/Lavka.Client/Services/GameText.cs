using System.Globalization;
using Lavka.Contracts;

namespace Lavka.Client.Services;

internal static class GameText
{
    private const long MillisecondsPerTradingDay = 720L * 60_000;
    private static readonly NumberFormatInfo Russian = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = "\u00a0",
        NegativeSign = "−"
    };

    internal static IReadOnlyList<(string Type, string Label)> OperationTypes { get; } =
    [
        ("sale", "Продажа"),
        ("order", "Заказ"),
        ("delivery", "Поставка"),
        ("operating_expense", "Расход смены"),
        ("arrears_payment", "Оплата долга"),
        ("opening_cash", "Стартовая касса"),
        ("opening_stock", "Стартовый запас"),
        ("upgrade", "Обустройство магазина"),
        ("branch-setup", "Обустройство второй точки"),
        ("withdrawal", "Изъятие владельцем"),
        ("owner-contribution", "Вклад из кошелька"),
        ("external-contribution", "Вклад с подработки"),
        ("transfer-out", "Перевод из точки"),
        ("transfer-in", "Перевод в точку")
    ];

    internal static string Money(long kopecks)
    {
        var amount = kopecks / 100m;
        return $"{amount.ToString(kopecks % 100 == 0 ? "N0" : "N2", Russian)} ₽";
    }

    internal static string SignedMoney(long kopecks) =>
        kopecks > 0 ? $"+{Money(kopecks)}" : Money(kopecks);

    internal static string SignedUnits(int units) =>
        units > 0 ? $"+{units.ToString("N0", Russian)} шт." : $"{units.ToString("N0", Russian)} шт.";

    internal static string OperationLabel(string type) =>
        OperationTypes.FirstOrDefault(option => option.Type == type).Label ?? "Операция";

    internal static string StoreName(string id) => id switch
    {
        "home" => "У дома",
        "station" => "У вокзала",
        _ => id
    };

    internal static string Stage(string stage) => stage switch
    {
        "shop" => "Магазин",
        "branch" => "Вторая точка",
        _ => "Ларёк"
    };

    internal static string Forecast(int hundredths) =>
        (hundredths / 100m).ToString("0.##", Russian);

    internal static int Day(long gameMilliseconds) =>
        checked((int)(gameMilliseconds / MillisecondsPerTradingDay) + 1);

    internal static string ScenarioStatus(string status) => status switch
    {
        "queued" => "В очереди",
        "running" => "Идёт расчёт",
        "paused" => "Пауза",
        "completed" => "Готово",
        "cancelled" => "Остановлен",
        "failed" => "Ошибка",
        _ => "Ожидает обновления"
    };

    internal static string Clock(long gameMilliseconds) =>
        FormatClock(gameMilliseconds % MillisecondsPerTradingDay);

    internal static string Clock(OperationDto operation) =>
        FormatClock(operation.GameTimeMilliseconds - (operation.TradingDay - 1L) * MillisecondsPerTradingDay);

    internal static string Clock(ActivityDto activity)
    {
        var onClosingBoundary = activity.GameTimeMilliseconds > 0
            && activity.GameTimeMilliseconds % MillisecondsPerTradingDay == 0;
        return onClosingBoundary && (activity.Type is "closing_queue" or "operating_expense" or "arrears_payment")
            ? FormatClock(MillisecondsPerTradingDay)
            : Clock(activity.GameTimeMilliseconds);
    }

    private static string FormatClock(long millisecondsInDay)
    {
        var minutes = millisecondsInDay / 60_000 + 8 * 60;
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    internal static string Due(long gameMilliseconds, int currentDay)
    {
        var day = gameMilliseconds / MillisecondsPerTradingDay + 1;
        var clock = Clock(gameMilliseconds);
        return day == currentDay ? clock : $"день {day}, {clock}";
    }

    internal static string Duration(long milliseconds)
    {
        if (milliseconds <= 0)
            return "0 мин";
        var totalMinutes = milliseconds / 60_000;
        if (totalMinutes == 0)
            return "меньше минуты";
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (hours == 0)
            return $"{minutes:N0} мин";
        return minutes == 0 ? $"{hours:N0} ч" : $"{hours:N0} ч {minutes:N0} мин";
    }

    internal static string Elapsed(long milliseconds) =>
        $"{(milliseconds / 1000m).ToString("N2", Russian)} с";

    internal static string Acceptance(int basisPoints) =>
        $"{(basisPoints / 100m).ToString("0.##", Russian)}%";

    internal static string PriceInput(long kopecks) =>
        (kopecks / 100m).ToString("0.##", Russian);

    internal static bool TryPrice(string value, out long kopecks)
    {
        kopecks = 0;
        var normalized = value.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rubles)
            || rubles <= 0 || rubles > long.MaxValue / 100m)
            return false;

        var exactKopecks = rubles * 100m;
        if (exactKopecks != decimal.Truncate(exactKopecks))
            return false;
        kopecks = decimal.ToInt64(exactKopecks);
        return true;
    }
}
