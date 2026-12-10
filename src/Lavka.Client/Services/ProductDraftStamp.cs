namespace Lavka.Client.Services;

internal sealed record ProductDraftStamp(Guid Epoch, long CommandVersion, string StoreId, string ProductId);
