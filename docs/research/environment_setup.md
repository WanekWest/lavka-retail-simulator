# Среда разработки «Лавки»

## Исполняемая проверка 9 декабря 2026 года

На Debian GNU/Linux 13 x64 развернули официальный SDK 10.0.405 в каталоге `.tools/dotnet` рядом с папкой проекта. CLI из этого каталога подтвердил MSBuild 18.9.25, .NET Runtime 10.0.16 и ASP.NET Core Runtime 10.0.16. Использовался архив `dotnet-sdk-10.0.405-linux-x64.tar.gz` объёмом 243 163 691 байт. Локальная SHA-512 совпала с контрольной суммой для `linux-x64` в метаданных Microsoft. [Метаданные выпуска Microsoft](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json) · [Изолированная установка и SHA-512](https://learn.microsoft.com/en-us/dotnet/core/install/linux-scripted-manual)

```text
04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5
```

На этапе восстановления NuGet сформировал пять lock-файлов для `Lavka.Contracts`, `Lavka.Domain`, `Lavka.Client`, `Lavka.Server` и `Lavka.Tests`. Команда `dotnet restore Lavka.slnx -m:1` успешно завершила восстановление всех проектов. Повторное восстановление в полном прогоне использовало `--locked-mode`. [Протокол выполнения](../verification/EXECUTION_LOG.md)

В этой среде отдельный процесс TaskHost не смог связаться с MSBuild через именованный канал. Трассировка показала `Permission denied`, а диагностическое создание сокета `AF_UNIX` завершилось с `Operation not permitted`. С параметром `--in-process` исходные задачи Microsoft исполнились внутри MSBuild, а публикация сохранила запуск линковщика ILLink. В Linux-прогоне от 9 декабря 2026 года получены Release-сборка с 0 предупреждений и 0 ошибок, 67 из 67 успешных тестов и публикация WASM. [Режимы запуска](../verification/CI_GUIDE.md) · [Итоговый протокол](../verification/RUNTIME_VERIFICATION.md)

Для браузерного этапа запустили Chromium Headless Shell 156.0.8078.129, установленный из подписанного снимка Debian, и проверили опубликованную игру с C#-сервером. Протоколы фиксируют 35 проверок этой сессии. Windows и GitHub Actions не запускались. [Первый браузерный маршрут](../verification/BROWSER_ACCEPTANCE.md) · [Проверка публикации](../verification/BROWSER_PUBLISHED.md) · [Вкладки и поиск](../verification/BROWSER_TABS_AND_SEARCH.md)

## История первоначальной проверки среды

Проверка 9 декабря 2026 года, Debian GNU/Linux 13, Linux x64. Область проверки — рабочая папка проекта, установленные зависимости среды и доступные официальные сервисы.

| Проверка | Результат |
| --- | --- |
| .NET SDK 10 | В PATH и штатных каталогах установки отсутствует. В рабочей папке нет дистрибутива SDK или NuGet-кэша. В пользовательском каталоге .dotnet присутствует каталог криптографии corefx, исполняемого файла SDK в нём нет. |
| Изолированная установка .NET | Microsoft публикует SDK 10.0.405 для Linux x64. CLI установки, файл метаданных и точный URL архива из этой среды не ответили на HTTPS-подключение. curl завершился с кодом 28, HTTP 000. |
| NuGet | Сервисный индекс NuGet.org и публичный Microsoft dotnet-public не ответили на HTTPS-подключение. curl завершился с кодом 28, HTTP 000. |
| Сборка | dotnet --info, dotnet new, restore и build заблокированы отсутствием .NET 10. Отдельно подтверждена недоступность сети NuGet. |
| Playwright | Python Playwright 1.62.0 импортируется. Проверка launch для встроенного браузера получила ошибку отсутствующего Chromium Headless Shell ревизии 1234. |
| Системный Chromium | /usr/bin/chromium является оболочкой. При запуске Playwright она возвращает exitCode=127, отсутствует /usr/lib/chromium/chromium. |
| Загрузка браузера | Playwright CLI указывает Chromium 151.0.7922.34 и подходящий Chromium Headless Shell. Официальный CDN не ответил на HTTPS-подключение, curl (28), HTTP 000. |

### Проверенные адреса на первоначальном этапе

| Адрес | Результат из командной среды |
| --- | --- |
| https://dot.net/v1/dotnet-install.sh | Connection timed out, curl (28), HTTP 000 |
| https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json | Connection timed out, curl (28), HTTP 000 |
| https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json | Connection timed out, curl (28), HTTP 000 |
| https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-linux-x64.tar.gz | Connection timed out, curl (28), HTTP 000 |
| https://api.nuget.org/v3/index.json | Connection timed out, curl (28), HTTP 000 |
| https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json | Connection timed out, curl (28), HTTP 000 |
| https://cdn.playwright.dev/builds/cft/151.0.7922.34/linux64/chrome-headless-shell-linux64.zip | Connection timed out, curl (28), HTTP 000 |

### Первоначальные условия для исполняемой проверки

Для изолированного запуска нужен разрешённый доступ к официальному SDK и NuGet либо предоставленный архив Microsoft .NET 10 Linux x64 и локальный набор всех зависимостей проекта. Для браузерной проверки нужен локальный Chromium или комплект браузеров, совместимый с используемым Playwright.

Microsoft документирует распаковку SDK в произвольный каталог после сверки SHA-512. Проект SDK использует MIT. Условия для конкретного архива содержатся в LICENSE.txt и ThirdPartyNotices.txt. Установка в .tooling с DOTNET_CLI_HOME внутри этого каталога позволяет отделить состояние CLI от других проектов. Тест восстановления зависимостей следует провести с чистым NUGET_PACKAGES на реальных пакетах проекта, например на EF Core SQLite и Blazor WebAssembly.

- [Официальная загрузка Microsoft .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [Изолированная установка и проверка SHA-512](https://learn.microsoft.com/en-us/dotnet/core/install/linux-scripted-manual)
- [Лицензия .NET SDK](https://github.com/dotnet/sdk/blob/main/LICENSE.TXT)
- [Команда dotnet restore](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore)
- [Установка браузеров Playwright](https://playwright.dev/dotnet/docs/browsers)
