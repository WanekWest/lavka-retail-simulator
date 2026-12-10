# Полная реализация: контракт компонентов

Дата решения: 9 декабря 2026. Пользователь поручил реализовать весь согласованный объём, затем провести общую проверку и исправления. Этот файл расширяет `IMPLEMENTATION_CONTRACT.md`; при расхождении текущие DTO и этот контракт имеют приоритет. Экономические правила остаются в `design/02_GAMEPLAY_ECONOMY.md` и `config/economy.json`.

## Порядок работы и статус

1. Зафиксировать DTO; параллельно реализовать Domain, Server, Client в отдельных областях.
2. По ходу делать только проверки совместимости и устранять блокеры дальнейшей реализации. Замечания фиксировать для общего этапа.
3. После соединения компонентов выполнить финальную проверку, исправления и повтор затронутых сценариев. Требования приёмки не сокращаются.
4. Исходники без реального запуска C# имеют статус «реализовано, исполнением не проверено». Проверка Python и просмотр кода не заменяют сборку/браузер.

## Владение

- Интегратор: `Lavka.Contracts`, проекты/зависимости, конфигурация, документы, графика, выпуск.
- Domain: `Lavka.Domain` и `tests/Lavka.Tests/Domain`.
- Server: `Lavka.Server` и `tests/Lavka.Tests/Server`, кроме csproj и Data.
- Client: `Lavka.Client`, кроме csproj и `wwwroot/art`.
- Совместные изменения — через интегратора. DTO перечислены целиком в `GameContracts.cs`. Старые параметры записей сохранены; новые добавлены в конец.

## Полный объём

Две точки, 10 товаров, цены, поставки, очередь и касса; реальные игровые часы и отсутствие; правила пополнения и прогноз по спросу с историей/сбросом; отдельный кошелёк владельца и парные переводы; расходы, долг, подработка и возобновление; две ступени роста; поиск/постраничный журнал/отчёты и сверка; независимые учебные копии 7/30/60 дней; сохранения, резервные копии, новая игра и восстановление; миграция v0.1; доступный адаптивный интерфейс и реальные иллюстрации всех стадий.

## Domain: публичные методы

Сохраняются существующие сигнатуры и поведение для home:

```csharp
GameState Create(Guid saveId, int seed = 4815);
void AdvanceTo(GameState state, long targetGameMilliseconds);
OrderPreviewDto PreviewOrder(GameState state, string productId, int quantity);
Guid PlaceOrder(GameState state, string productId, int quantity, Guid orderId);
void ChangePrice(GameState state, string productId, long price);
StoreDto SnapshotStore(GameState state);
```

Новые методы:

```csharp
GameState CreatePreparedNetwork(Guid saveId, int seed = 4815);
void UpgradeLegacy(GameState state, IReadOnlyList<OperationDto>? currentDayOperations = null);
void ValidateState(GameState state);
OrderPreviewDto PreviewOrder(GameState state, string storeId, string productId, int quantity);
Guid PlaceOrder(GameState state, string storeId, string productId, int quantity, Guid orderId);
void ChangePrice(GameState state, string storeId, string productId, long price);
Guid? Execute(GameState state, GameCommandDto command);
IReadOnlyList<StoreDto> SnapshotStores(GameState state);
WalletDto SnapshotWallet(GameState state);
IReadOnlyList<ProgressionOptionDto> SnapshotProgression(GameState state);
MoneyPreviewDto PreviewMoney(GameState state, MoneyPreviewRequestDto request);
```

`Execute` обслуживает order/price/rule/reset-forecast/withdraw/redeposit/transfer/upgrade/open-branch/outside-work/resume. Clock speed и acknowledge-return остаются серверными командами. `CommandId` используется как ID ручного заказа и причинная ссылка. Домен не проверяет HTTP epoch/version; сервер делает это перед выполнением.

`GameState.Kiosk` сохраняется для совместимости старого JSON; добавляется nullable `Station`, версия структуры и кошелёк. Home Id=`home`, Station Id=`station`. Для воспроизводимых копий сохраняется `DeterminismId` исходного мира (по умолчанию SaveId); назначение копии нового SaveId не меняет идентификаторы её бизнес-событий. Не учитывать реальный UTC или новый Guid в симуляции.

Все новые накопительные счётчики — отдельные от дневных. В snapshot товары можно вернуть все 10 с `Unlocked=false`; недоступные не участвуют в потоке/правилах и отклоняются командами. Формулы, запреты и лимиты возвращает домен, клиент не переписывает баланс.

Дельты после успешного изменения:

```csharp
[JsonIgnore] List<OperationDto> PendingOperations;
[JsonIgnore] List<RuleDecisionDto> PendingRuleDecisions;
[JsonIgnore] List<ForecastChangeDto> PendingForecastChanges;
[JsonIgnore] List<DemandEventDto> PendingDemandEvents;
[JsonIgnore] List<DayResultDto> PendingDayResults;
```

Сервер сохраняет все дельты и состояние одной транзакцией и очищает их только после успешного commit. Ни один полный журнал не накапливается внутри WorldJson. Допустимы последние решения в параметрах правила и до 100 событий Activity. Отдельные sequence-оси сигналов монотонны. Demand `Type`: accepted / price-refused / sold / stockout / queue-full / patience / closing. BasketId связывает запрос и его количественные исходы, время создания относится к когорте, время события — к исполнению. При миграции отсутствие старой подробной истории спроса помечается границей `DetailedDemandSinceGameMilliseconds`; не восстанавливать вымышленные наблюдения.

Подготовленная сеть — явно учебное состояние: две точки, исходные цены, все правила включены, достаточный стартовый капитал и запас, нулевые результаты торговли. Начальные активы проводятся как учебные стартовые записи, не как заработанная прибыль. Учебная подготовка не покупает развитие в основном мире. Исходное состояние сохраняется для повторения.

Типы финансового журнала сохраняют текущие `opening_cash`, `opening_stock`, `order`, `delivery`, `sale`, `operating_expense`, `arrears_payment`. Новые: `upgrade`, `branch-setup`, `withdrawal`, `owner-contribution`, `external-contribution`, `transfer-out`, `transfer-in`. Изъятие/возврат несут WalletDelta и WalletAfter; не дублировать изменение кассы отдельной строкой кошелька. Две стороны перевода имеют общий RelatedId. UnitPrice/UnitCost фиксируют совершённую сделку. Долг оплачивается собственной строкой, начисление не повторяет прибыль при погашении.

## Server: HTTP API

Сохраняются SignalR `/hubs/game`, health и существующие маршруты. Все деньги — целые копейки. 400 — формат, 409 — конфликт epoch/version/idempotency, 422 — бизнес-ограничение. Same-origin local server. Операции эпохи не смешиваются.

| Метод и путь | Запрос | Ответ |
|---|---|---|
| GET `/api/v1/game` | — | GameSnapshotDto |
| POST `/api/v1/game/commands` | GameCommandDto | CommandReceiptDto |
| POST `/api/v1/game/preview` | OrderPreviewRequestDto | OrderPreviewDto |
| POST `/api/v1/game/money-preview` | MoneyPreviewRequestDto | MoneyPreviewDto с CommandVersion |
| POST `/api/v1/game/presence` | PresenceDto | текущий контракт |
| GET `/api/v1/game/progress` | — | CatchUpProgressDto |
| GET `/api/v1/stock` | storeId, q | IReadOnlyList<ProductDto> |
| GET `/api/v1/operations` | storeId, productId, type, q, fromDay, toDay, day (совместимость), snapshot, before, epoch, relatedId | OperationPageDto |
| GET `/api/v1/reports` | storeId, fromDay, toDay, snapshot, epoch, productId, type, q | BusinessReportDto |
| GET `/api/v1/rule-decisions` | storeId, productId, before, snapshot, epoch | RuleDecisionPageDto |
| GET `/api/v1/forecast-changes` | storeId, productId, before, snapshot, epoch | ForecastChangePageDto |
| GET `/api/v1/scenarios` | — | IReadOnlyList<ScenarioDto> |
| POST `/api/v1/scenarios` | ScenarioStartDto | ScenarioDto |
| POST `/api/v1/scenarios/{id}/control` | ScenarioControlDto | ScenarioDto |
| GET `/api/v1/scenarios/{id}` | — | ScenarioDto |
| GET `/api/v1/scenarios/{id}/operations` | те же фильтры | OperationPageDto |
| GET `/api/v1/scenarios/{id}/reports` | те же фильтры | BusinessReportDto |
| GET `/api/v1/backups` | — | IReadOnlyList<SaveBackupDto> |
| POST `/api/v1/backups` | BackupRequestDto | SaveBackupDto |
| POST `/api/v1/backups/{id}/restore` | RestoreBackupDto | WorldChangeReceiptDto |
| POST `/api/v1/game/new` | NewGameDto | WorldChangeReceiptDto |

Не более 50 строк на страницу. Фильтры и итоги действуют на весь зафиксированный срез. Поиск не меняет денежное равенство всей выбранной точки: `BusinessReportDto` отдельно содержит финансовую сверку по store+day и суммы отфильтрованных строк. `ScopeNote` объясняет это. `snapshot` для журнала и отчёта один. Интервалы дней включают оба конца; начальный баланс — сумма проводок строго раньше FromDay; стартовые активы дня 1 отражаются в поступлениях/остатках, не доходах. Demand по когорте, состояние исходов ограничивается тем же зафиксированным временем среза; incomplete legacy coverage явно указать.

Operations/Reports дополнительно принимают `viewId` и возвращают `ViewId`: серверная закладка фиксирует одновременно cutoff всех журналов, даже когда новых денежных операций нет. Клиент переносит viewId между журналом и отчётом. Потерянная/устаревшая закладка или другой epoch даёт 409 с просьбой обновить срез, а не незаметно заменяет данные. Разрешён ограниченный кэш закладок; сохранять их между перезапусками не обязательно.

Истории решений и прогнозов также возвращают Epoch и требуют его при продолжении пагинации. После смены поколения старая страница не объединяется с новой. Исторический числовой financial snapshot без ViewId допустим для финансового журнала; полный отчёт с боковыми потоками требует реальную согласованную закладку, иначе возвращает 409. Подтверждение нового отчёта возврата требует точный SummaryId (старые сохранённые квитанции повторяются до этой проверки).

Возврат: сохранённые исходные счётчики и sequence, итог по каждой точке. Подтверждение содержит SummaryId, не удаляет другой отчёт. Длительный catch-up публикует последний подтверждённый state + progress и не блокирует heartbeat/UI; основной расчёт продолжается транзакционными порциями. Лимит отсутствия сохраняется в БД и не обнуляется чтением progress.

## Сохранение, миграции, копии

Формат сохранения 2 хранит точный исходный EconomyJson/hash/version. Обычный перезапуск использует этот JSON даже после правки файла; новая игра читает новый конфиг. v0.1 без JSON мигрирует только при наличии файла с тем же сохранённым SHA256; перед миграцией создаётся резервная копия. Другой хеш не подменяет баланс старого мира. Доменная миграция сохраняет Kiosk/очередь/заказы/деньги/курсор, получает текущие операции для точной дневной суммы; подробные старые потери не изобретаются.

Snapshots/ledger/все сигналы/receipt коммитятся атомарно. Проверка загрузки и восстановление используют ValidateState и независимую сверку журнала; неверный backup не меняет текущую игру. Backup ID непрозрачный, клиент не передаёт путь. Для резервного копирования SQLite использовать BackupDatabase. Восстановление переносит проверенный core в одной транзакции и создаёт новый epoch. Административные RequestId receipts хранятся вне заменяемого core, поэтому повтор restore/new возвращает тот же результат. Новая игра делает резервную копию старой.

ScenarioStart Source = `current` / `prepared-network`; Days только 7,30,60. RepeatScenarioId использует сохранённый исходник выбранной копии, не текущий мир. Копия имеет собственный Id/SaveId, состояние, закреплённый JSON, ledger и сигналы. Сервер обрабатывает ограниченные порции между основными тиками, сохраняет cursor+rows+progress атомарно. Status: queued/running/paused/completed/cancelled/failed. Control Action: pause/resume/cancel. Перезапуск продолжает running; pause сохраняется. Исключение остаётся в Error. Состояние/кошелёк/эпоха/лимит отсутствия основной игры не меняются действиями копии.

## Client: поведение

Одна активная точка для сцены/управления; сеть выбирается в отчётах. Разделы: Смена, Товары/Закупки, Автоматика, Учёт, Развитие, Сохранения. Можно организовать вкладки внутри без пустых кнопок. Для денежных/необратимых игровых команд — предварительный расчёт и понятное подтверждение, сохраняем CommandId при неизвестном HTTP-исходе. При смене epoch обновить мир/фильтры/выбор точки и не повторять старую бизнес-команду новым ID автоматически. Все формы сообщают результат/ошибку и ограничение. Учебный режим явно подписан, основная игра доступна.

Новые DTO добавить в source-generated GameJsonContext. Все тексты по-русски; названия операций, причин и статусов переводить. Деньги форматировать из копеек. Поддержать клавиатуру, aria-live обратную связь, prefers-reduced-motion, адаптивные панели. Иллюстрации `art/kiosk-background.png`, `art/shop-background.png`, `art/branch-background.png`; счётчики/товары/очередь рисует реальный UI.
