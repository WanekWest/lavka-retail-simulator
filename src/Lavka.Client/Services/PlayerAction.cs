namespace Lavka.Client.Services;

public sealed record PlayerAction(
    string Kind, string StoreId = "home", string? ProductId = null,
    int Quantity = 0, int Speed = 0, long Price = 0, long Amount = 0,
    string? TargetStoreId = null, bool Enabled = false, int Threshold = 0,
    int CoveragePercent = 100, Guid? SummaryId = null, long? QuotedVersion = null, Guid? ExpectedEpoch = null);
