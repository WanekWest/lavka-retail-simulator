using System.Text.Json;
using System.Text.Json.Serialization;
using Lavka.Contracts;

namespace Lavka.Client.Services;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(GameSnapshotDto))]
[JsonSerializable(typeof(GameCommandDto))]
[JsonSerializable(typeof(CommandReceiptDto))]
[JsonSerializable(typeof(OrderPreviewRequestDto))]
[JsonSerializable(typeof(OrderPreviewDto))]
[JsonSerializable(typeof(OperationPageDto))]
[JsonSerializable(typeof(ApiErrorDto))]
[JsonSerializable(typeof(CatchUpProgressDto))]
[JsonSerializable(typeof(MoneyPreviewRequestDto))]
[JsonSerializable(typeof(MoneyPreviewDto))]
[JsonSerializable(typeof(BusinessReportDto))]
[JsonSerializable(typeof(RuleDecisionPageDto))]
[JsonSerializable(typeof(ForecastChangePageDto))]
[JsonSerializable(typeof(ScenarioDto))]
[JsonSerializable(typeof(ScenarioStartDto))]
[JsonSerializable(typeof(ScenarioControlDto))]
[JsonSerializable(typeof(BackupRequestDto))]
[JsonSerializable(typeof(RestoreBackupDto))]
[JsonSerializable(typeof(NewGameDto))]
[JsonSerializable(typeof(SaveBackupDto))]
[JsonSerializable(typeof(WorldChangeReceiptDto))]
[JsonSerializable(typeof(IReadOnlyList<ProductDto>), TypeInfoPropertyName = "ProductList")]
[JsonSerializable(typeof(IReadOnlyList<ScenarioDto>), TypeInfoPropertyName = "ScenarioList")]
[JsonSerializable(typeof(IReadOnlyList<SaveBackupDto>), TypeInfoPropertyName = "BackupList")]
internal sealed partial class GameJsonContext : JsonSerializerContext
{
}
