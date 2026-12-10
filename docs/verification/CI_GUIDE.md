# Единая проверка после реализации

Из корня проекта на Linux запустите `bash scripts/verify.sh`, на Windows используйте `./scripts/verify.ps1` в PowerShell. Скрипты проверяют наличие .NET 10, выполняют восстановление по зафиксированным зависимостям (`--locked-mode`), Release-сборку, исполняемые тесты xUnit v3 и публикацию. Ошибка этапа останавливает прогон. Журнал с выбранным режимом сборки записывается в `artifacts/verify.log`, отчёт тестов в `artifacts/test-results/lavka-tests.xml`, опубликованные файлы в `artifacts/publish/`. После проверки SDK скрипты удаляют результаты тестов и публикации предыдущего прогона. [Bash](../../scripts/verify.sh) · [PowerShell](../../scripts/verify.ps1)

## Режим сборки при недоступности именованных каналов

По умолчанию работает стандартный TaskHost. На проверенном Debian 13 подключение MSBuild к именованному каналу было заблокировано. Если среда возвращает `MSB4216` именно из-за ограничения локального IPC, Linux-скрипт принимает `bash scripts/verify.sh --in-process`. У PowerShell-скрипта предусмотрен ключ `./scripts/verify.ps1 -InProcessBuild`.

В этом режиме адаптер импортируется только для проверки и регистрирует четыре задачи WASM и две задачи ILLink из исходных DLL Microsoft в процессе Core MSBuild проекта `Lavka.Client`. Исходные цели компиляции и публикации выполняются полностью. Задача ILLink по-прежнему запускает линковщик, который обрабатывает клиентские сборки при публикации. [Адаптер задач MSBuild](../../scripts/verify-inprocess.targets) · [Документация UsingTask](https://learn.microsoft.com/en-us/visualstudio/msbuild/usingtask-element-msbuild)

В прогоне от 9 декабря 2026 года на Linux этот режим дал 67 из 67 успешных тестов, Release-сборку с 0 предупреждений и 0 ошибок и успешную публикацию. Windows и GitHub Actions в этой сессии не запускались. [Журнал сессии](EXECUTION_LOG.md) · [Итоговый протокол](RUNTIME_VERIFICATION.md)

## Ручной запуск на GitHub

В проект включён [.github/workflows/final-verification.yml](../../.github/workflows/final-verification.yml). Он начнёт работать только после загрузки проекта в репозиторий и ручного выбора **Actions → Final verification → Run workflow**. Загрузка исходников сама по себе этот workflow не запускает.

Две независимые задачи используют Windows и Linux, устанавливают .NET 10 и запускают те же скрипты со стандартным TaskHost. Они сохраняют журнал, XML тестов, опубликованные файлы при успешной публикации и пять файлов `packages.lock.json`. Права ограничены чтением репозитория. Workflow запускает проверку вручную и хранит артефакты семь дней в пределах ограничений аккаунта GitHub Actions.

Проверка браузера и снимки работающего приложения входят в отдельные маршруты после публикации. Выполненные проверки сессии собраны в браузерных протоколах. [Первый браузерный маршрут](BROWSER_ACCEPTANCE.md) · [Проверка публикации](BROWSER_PUBLISHED.md) · [Вкладки и поиск](BROWSER_TABS_AND_SEARCH.md)

Первоначальный план предусматривал создание lock-файлов после первого успешного восстановления. Этот этап выполнен 9 декабря 2026 года для всех пяти проектов, и скрипты проверяют полученные зависимости через `--locked-mode`. [Протокол настройки среды](../research/environment_setup.md)

## Проверенные первоисточники конфигурации

Изучены 9 декабря 2026; использованы опубликованные примеры основных версий Actions:

- [actions/checkout](https://github.com/actions/checkout) — checkout@v7.
- [actions/setup-dotnet](https://github.com/actions/setup-dotnet) — setup-dotnet@v6, SDK `10.0.x`.
- [actions/upload-artifact](https://github.com/actions/upload-artifact) — upload-artifact@v7, отдельные имена для матрицы и параметр retention-days.

Обновление major-версий Actions в будущем требует отдельного чтения их документации и запуска workflow. Эти внешние средства не участвуют в работе самой игры.
