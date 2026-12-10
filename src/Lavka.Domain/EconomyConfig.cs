using System.Text.Json;

namespace Lavka.Domain;

internal sealed record ProductRule(string Id, string Name, long Cost, long Reference,
    int Elasticity, int Weight, int OpeningStock, int Prior, string Stage);
internal sealed record StageRule(int Capacity, int ArrivalRate, long ServiceInterval, int WaitingPlaces, long Patience, long Fee);
internal sealed record TrafficPeriod(int Start, int End, int Percent);

public sealed class EconomyConfig
{
    internal int DayMinutes { get; }
    internal long DayLength => DayMinutes * 60_000L;
    internal long DeliveryDelay { get; }
    internal long StartCash { get; }
    internal Dictionary<string, StageRule> Stages { get; } = new(StringComparer.Ordinal);
    internal int RuleInterval { get; }
    internal int DefaultCoverage { get; }
    internal int[] Coverages { get; }
    internal int OldWeight { get; }
    internal int ObservedWeight { get; }
    internal int Divisor { get; }
    internal int UpgradeDays { get; }
    internal int UpgradeUnits { get; }
    internal long UpgradeExpense { get; }
    internal long UpgradeRemaining { get; }
    internal int NetworkDays { get; }
    internal int NetworkUnits { get; }
    internal long NetworkExpense { get; }
    internal long NetworkCapital { get; }
    internal long NetworkRemaining { get; }
    internal long WorkCashThreshold { get; }
    internal long WorkContribution { get; }
    internal int WorkMinutes { get; }
    internal int DoubleBasketPercent { get; }
    internal int MaxPricePercent { get; }
    internal int ReferenceAcceptance { get; }
    internal int MinAcceptance { get; }
    internal int MaxAcceptance { get; }
    internal List<TrafficPeriod> Traffic { get; } = [];
    internal List<ProductRule> Products { get; } = [];
    internal List<ProductRule> KioskProducts { get; } = [];

    public static EconomyConfig Load(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new EconomyConfig(document.RootElement);
    }

    private EconomyConfig(JsonElement root)
    {
        static int Integer(JsonElement obj, string key, int min, int max = int.MaxValue)
        {
            int value = obj.GetProperty(key).GetInt32();
            if (value < min || value > max)
                throw new InvalidDataException($"Недопустимое значение {key}.");
            return value;
        }

        static long Money(JsonElement obj, string key, long min)
        {
            long value = obj.GetProperty(key).GetInt64();
            if (value < min) throw new InvalidDataException($"Недопустимая сумма {key}.");
            return value;
        }


        DayMinutes = Integer(root.GetProperty("clock"), "tradeMinutesPerDay", 1);
        DeliveryDelay = Integer(root, "deliveryMinutes", 1) * 60_000L;
        StartCash = Money(root, "startCash", 0);
        foreach (var id in new[] { "kiosk", "shop", "branch" })
        {
            var stage = root.GetProperty("stages").GetProperty(id);
            Stages.Add(id, new(Integer(stage, "capacityUnits", 1), Integer(stage, "visitsPer100Minutes", 0, 100),
                Integer(stage, "serviceMinutes", 1) * 60_000L, Integer(stage, "waitingPlaces", 1),
                Integer(stage, "patienceMinutes", 1) * 60_000L, Money(stage, "operatingCost", 0)));
        }
        RuleInterval = Integer(root, "ruleIntervalMinutes", 1);
        DefaultCoverage = Integer(root, "ruleCoveragePercentDefault", 1);
        Coverages = root.GetProperty("ruleCoverageOptionsPercent").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        if (!Coverages.Contains(DefaultCoverage) || Coverages.Any(x => x <= 0))
            throw new InvalidDataException("Неверное покрытие закупки.");
        var training = root.GetProperty("trainingWeight");
        OldWeight = Integer(training, "old", 0);
        ObservedWeight = Integer(training, "observed", 1);
        Divisor = Integer(training, "divisor", 1);
        if (Divisor != OldWeight + ObservedWeight) throw new InvalidDataException("Неверные веса прогноза.");
        var upgrade = root.GetProperty("upgrade");
        UpgradeDays = Integer(upgrade, "days", 0);
        UpgradeUnits = Integer(upgrade, "unitsSold", 0);
        UpgradeExpense = Money(upgrade, "expense", 0);
        UpgradeRemaining = Money(upgrade, "minRemainingCash", 0);
        var network = root.GetProperty("network");
        NetworkDays = Integer(network, "profitableShopDays", 0);
        NetworkUnits = Integer(network, "chainUnitsSold", 0);
        NetworkExpense = Money(network, "expense", 0);
        NetworkCapital = Money(network, "branchCapital", 0);
        NetworkRemaining = Money(network, "minRemainingCash", 0);
        var recovery = root.GetProperty("recovery");
        WorkCashThreshold = Money(recovery, "lowAvailableCash", 0);
        WorkContribution = Money(recovery, "outsideWorkContribution", 0);
        WorkMinutes = Integer(recovery, "workMinutes", 1);
        if (Integer(recovery, "maxPerStorePerDay", 1) != 1)
            throw new InvalidDataException("Поддерживается одна подработка в день.");
        var price = root.GetProperty("price");
        MaxPricePercent = Integer(price, "maxReferencePercent", 100);
        MinAcceptance = Integer(price, "minAcceptancePercent", 0, 100);
        MaxAcceptance = Integer(price, "maxAcceptancePercent", MinAcceptance, 100);
        ReferenceAcceptance = Integer(price, "referenceAcceptancePercent", MinAcceptance, MaxAcceptance);
        var traffic = root.GetProperty("traffic");
        DoubleBasketPercent = Integer(traffic, "twoUnitBasketPercent", 0, 100);
        int end = 0;
        foreach (var period in traffic.GetProperty("periods").EnumerateArray())
        {
            if (period.GetArrayLength() != 3) throw new InvalidDataException("Неверный период трафика.");
            var interval = new TrafficPeriod(period[0].GetInt32(), period[1].GetInt32(), period[2].GetInt32());
            if (interval.Start != end || interval.End <= end || interval.End > DayMinutes || interval.Percent < 0)
                throw new InvalidDataException("Периоды трафика должны покрывать смену по порядку.");
            Traffic.Add(interval);
            end = interval.End;
        }
        if (end != DayMinutes) throw new InvalidDataException("Трафик не покрывает смену.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("products").EnumerateArray())
        {
            var stage = item.GetProperty("stage").GetString();
            if (stage is not ("kiosk" or "shop")) throw new InvalidDataException("Неизвестный этап товара.");
            string? id = item.GetProperty("id").GetString();
            string? name = item.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !ids.Add(id))
                throw new InvalidDataException("У товара должны быть уникальный код и название.");
            long cost = Money(item, "cost", 1);
            var product = new ProductRule(id, name, cost, Money(item, "reference", cost),
                Integer(item, "elasticity", 0), Integer(item, "weight", 1), Integer(item, "openingStock", 0),
                Integer(item, "prior", 0), stage);
            _ = MaximumPrice(product);
            Products.Add(product);
            if (stage == "kiosk") KioskProducts.Add(product);
        }
        if (KioskProducts.Count == 0 || KioskProducts.Sum(p => (long)p.OpeningStock) > Stages["kiosk"].Capacity)
            throw new InvalidDataException("Недопустимый начальный ассортимент или остаток.");

    }

    internal long MaximumPrice(ProductRule product) =>
        checked((long)((Int128)product.Reference * MaxPricePercent / 100));

    internal ProductRule Product(string id) => Products.FirstOrDefault(p => p.Id == id)
        ?? throw new GameRuleException("unknown_product", "Такого товара нет в каталоге.");
}
