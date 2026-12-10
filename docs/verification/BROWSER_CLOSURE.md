# Дополнительные браузерные проверки по реестру Лавки

Маршруты выполнены на финальной опубликованной сборке в Chromium 156.0.8078.129. Использованы раздельные SQLite-каталоги. Сетевой снимок с развитыми точками получен штатными HTTP-командами. Тест точной нехватки денег выполнен на отдельной конфигурации экономики. [Машиночитаемые наблюдения](BROWSER_CLOSURE.json)

| Критерий | Что наблюдалось в браузере |
|---|---|
| REQ‑01, REQ‑15 | Заказано 10 единиц хлеба. Приёмка добавила 10 единиц и списала 320 ₽. В журнале открыт именно хлебный чек на две единицы. Из поставки по связи открыт исходный заказ. Отдельно открыто погашение обязательства на 380 ₽, где товар обозначен как «Без товара». [Чек](screenshots/closure-bread-two-unit-receipt.png) · [Связь заказа и поставки](screenshots/closure-delivery-linked-order.png) · [Платёж](screenshots/closure-money-without-sku.png) |
| REQ‑07, REQ‑12 | В истории открыто успешное решение автоматики с остатком, количеством в пути, версией прогноза, ограничениями и переходом к реальному заказу. В тесте с 2 единицами в пути и нулевым бюджетом отображена причина «Недостаточно свободных денег». Заказ из заблокированного решения не создан. [Успешное решение](screenshots/closure-successful-rule.png) · [Связанный заказ](screenshots/closure-rule-linked-order.png) · [Блокировка](screenshots/closure-rule-budget-block.png) |
| REQ‑08 | Для воды в точке «У дома» наблюдение 43 единиц изменило прогноз с 27,64 до 31,48. В истории при неизменных пороге 7 и покрытии 100% цель изменилась с 28 до 32. Первое решение дня 6 использовало версию 6. В свежем хлебном прогоне цель осталась 52 после округления, поэтому изменение цели сверено на фактической истории воды. [История целей](screenshots/closure-learned-rule-target.png) · [Наблюдение](screenshots/closure-learned-water-forecast.png) |
| REQ‑10 | В тестовой экономике свободно 100 ₽, хлеб стоит 50 ₽ в закупке. На три единицы интерфейс показал потребность в 150 ₽ и нехватку 50 ₽. Кнопка заказа заблокирована, запас и касса совпали со снимком до запроса. [Точная нехватка](screenshots/closure-exact-50-ruble-deficit.png) |
| REQ‑18 | На активной сцене наблюдалось появление изображения посетителя в очереди. Идентификатор посетителя из снимка очереди совпал с `RelatedId` чека. После обслуживания в DOM наблюдалось изображение уходящего посетителя. [Уход со сцены](screenshots/closure-shopper-departure.png) |
| REQ‑19 | Реальный 60-дневный журнал на 50 строк проверен при 320, 360 и 1440 CSS px. На узких экранах прокручивалась таблица внутри своего контейнера, ширина страницы оставалась равной ширине окна. При удвоении только вычисленных CSS-размеров текста в Chromium заголовок вырос до 96 px, переход далее оставался видимым и ширина страницы сохранилась 1440 px. [320 px](screenshots/closure-large-journal-320.png) · [360 px](screenshots/closure-large-journal-360.png) · [Текст 200%](screenshots/closure-text-only-200.png) |
| REQ‑27 | Первый HTTP-ответ с сохранённой сводкой активного отсутствия оборван после получения от сервера. Повтор показал тот же ID и итог. До повтора и после него побайтно совпали 10 строк истории до границы полученного снимка. В период отсутствия сервер записал три операции, дубли по связям продаж и поставок не появились. [Сводка после повтора](screenshots/closure-return-response-retry.png) |
| REQ‑31 | В двух открытых вкладках отключён HTTP API. Обе показывали последний снимок и блокировали команды, а сервер за это время провёл операцию. После восстановления API обе вкладки сошлись на одинаковых видимых часах. [Отказ API](screenshots/closure-two-tabs-api-off.png) |
| REQ‑37 | При открытом большом журнале и основной смене ×4 Chromium получил 19 событий `StateChanged` за 10,012 с. Максимум в любом измеренном скользящем окне 1 000 мс составил 2 события. В журнале оставалось 50 строк страницы. |
| REQ‑38 | Одна вкладка открыла цену хлеба 55 ₽ и ввела 57 ₽. Другая сохранила 81 ₽. Отправка старого черновика получила HTTP 409 с кодом `command_version`. Первая вкладка показала сообщение о конфликте и сохранённую цену 81 ₽, а кнопка загрузки текущей цены обновила черновик в соответствии с сервером. [Конфликт цены](screenshots/closure-price-conflict.png) |
| REQ‑40 | С одной исходной конфигурацией запущены две учебные копии с отдельными ID. Обе завершились с 2 101 операцией. По ссылке возврата открылась та же основная игра с прежним `saveId`, epoch, курсором и последовательностью 11. Активное отсутствие до и после учебной копии дало тот же коэффициент 72 игровых мс за учтённую реальную мс. |

Короткие интервалы отсутствия проверяли сохранение поведения браузера при возврате. Границу часа и дополнительные точки сбоя пересчёта покрывает отдельная приёмка на управляемых часах. Режим текста 200% измерен через браузерное применение CSS к фактическим элементам, отдельно от проверки масштаба страницы. [Основной протокол браузера](BROWSER_ACCEPTANCE.md) · [Протокол публикации](BROWSER_PUBLISHED.md)

## Воспроизведение из опубликованной папки

Сначала выполните проверку и публикацию из [README](../../README.md). Для браузерной автоматизации нужны Python с пакетом Playwright и установленный Chromium. Перед запуском задайте `LAVKA_CHROMIUM` с абсолютным путём к исполняемому файлу Chromium или Chromium Headless Shell. Запускайте команды ниже из корня проекта.

```bash
# Допустимые сценарии: price-conflict, flow, cash, learned-fixture, journal, network.
# Например: export LAVKA_CLOSURE_CASE=learned-fixture
set -eu
case_name="${LAVKA_CLOSURE_CASE:-price-conflict}"
: "${LAVKA_CHROMIUM:?Укажите абсолютный путь к Chromium или Headless Shell}"
repo="$PWD"
trial="$(mktemp -d)"
mkdir "$trial/publish" "$trial/data"
cp -R artifacts/publish/. "$trial/publish/"
url=http://127.0.0.1:5091

if [ "$case_name" = learned-fixture ]; then
    LAVKA_ACCEPTANCE_FIXTURES="$trial/fixtures" dotnet run --project tests/Lavka.Tests \
      --configuration Release --no-build -- \
      --filter 'FullyQualifiedName~DefaultKioskGrowsThroughBothHttpTransitions' --no-ansi
    cp "$trial/fixtures/branch/lavka.db" "$trial/data/lavka.db"
fi

if [ "$case_name" = cash ]; then
    python - "$trial/publish/Data/economy.json" <<'PY'
import json
import sys
from pathlib import Path

path = Path(sys.argv[1])
economy = json.loads(path.read_text())
economy['startCash'] = 10000
economy['stages']['kiosk']['visitsPer100Minutes'] = 1
next(product for product in economy['products'] if product['id'] == 'bread')['cost'] = 5000
path.write_text(json.dumps(economy, ensure_ascii=False))
PY
fi

(
    cd "$trial/publish"
    exec env ASPNETCORE_ENVIRONMENT=Production Lavka__DataDirectory="$trial/data" \
      dotnet ./Lavka.Server.dll --urls "$url"
) >"$trial/server.log" 2>&1 &
server_pid=$!
trap 'kill "$server_pid" 2>/dev/null || true; wait "$server_pid" 2>/dev/null || true' EXIT
for attempt in $(seq 1 40); do
    if curl --noproxy '*' --fail --silent "$url/health" >/dev/null; then break; fi
    sleep 1
done
curl --noproxy '*' --fail --silent "$url/health" >/dev/null

if [ "$case_name" = journal ]; then
    python - "$url" <<'PY'
import json
import sys
import time
import uuid
from urllib.request import Request, urlopen

api = sys.argv[1] + '/api/v1'
with urlopen(api + '/game', timeout=10) as response:
    save = json.load(response)
payload = {'requestId': str(uuid.uuid4()), 'expectedEpoch': save['epoch'],
           'days': 60, 'source': 'prepared-network'}
request = Request(api + '/scenarios', data=json.dumps(payload).encode(),
                  headers={'Content-Type': 'application/json'}, method='POST')
with urlopen(request, timeout=10) as response:
    run = json.load(response)
for attempt in range(180):
    with urlopen(f"{api}/scenarios/{run['id']}", timeout=10) as response:
        run = json.load(response)
    if run['status'] == 'completed':
        print(run['id'])
        break
    if run['status'] == 'failed':
        raise RuntimeError(run.get('error', 'Учебная копия завершилась ошибкой'))
    time.sleep(1)
else:
    raise TimeoutError('Учебная копия не завершилась за время ожидания')
PY
fi

python "$repo/scripts/browser_closure.py" --url "$url" \
  --chromium "$LAVKA_CHROMIUM" --database "$trial/data/lavka.db" \
  --output "$trial/results" --case "$case_name" --disposable-save
printf 'Данные прогона и снимки: %s\n' "$trial/results"
```

`flow`, `network` и `price-conflict` начинают с пустой папки данных. `cash` изменяет только JSON в копии публикации. `learned-fixture` создаёт историю штатных игровых команд через существующий тест прогрессии. Для `journal` сохранение с 60-дневной копией создаётся обычным POST к запущенному приложению. Внешние SQLite-файлы для этих шагов не требуются.

Команда теста прогрессии повторно создала три сохранения с успешными проверками SQLite `integrity_check` и `foreign_key_check`. Приведённый API-запрос повторно подготовил завершённый 60-дневный журнал с 17 725 денежными и товарными операциями. Контрольные суммы файлов фактически запущенных публикаций указаны в [наблюдениях](BROWSER_CLOSURE.json).
