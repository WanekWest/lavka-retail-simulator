# Сторонние компоненты и происхождение ресурсов

Исходный комплект содержит код и пять созданных NuGet файлов `packages.lock.json`. Комплект запуска содержит опубликованные серверные DLL, файлы клиента Blazor WASM и нативные SQLite-библиотеки. Список сверили с `Lavka.Server.deps.json`, `wwwroot/_framework`, каталогом `BlazorDebugProxy` и метаданными восстановленных пакетов. Для запуска сервера отдельно устанавливается ASP.NET Core Runtime 10.

## Компоненты комплекта запуска

| Компонент | Версия и область | Текст лицензии и сведения об авторах |
|---|---|---|
| ASP.NET Core, Blazor WebAssembly, JS interop и SignalR Client | 10.0.16, сервер и клиент | [MIT](licenses/DotNet-MIT.txt) · [Blazor notices](licenses/AspNetCore-Blazor-ThirdPartyNotices.txt) · [SignalR notices](licenses/AspNetCore-SignalR-ThirdPartyNotices.txt) · [Исходная лицензия ASP.NET Core 10.0.16](https://github.com/dotnet/aspnetcore/blob/v10.0.16/LICENSE.txt) |
| .NET Runtime WASM и Microsoft.Extensions | 10.0.16, среда Mono/WebAssembly в клиенте и вспомогательные библиотеки | [MIT](licenses/DotNet-MIT.txt) · [WASM runtime notices](licenses/DotNet-WASM-ThirdPartyNotices.txt) · [Extensions notices](licenses/DotNet-Extensions-ThirdPartyNotices.txt) · [Исходная лицензия .NET Runtime 10.0.16](https://github.com/dotnet/runtime/blob/v10.0.16/LICENSE.TXT) |
| EF Core, EF Core Relational, EF Core SQLite и Microsoft.Data.Sqlite.Core | 10.0.16, сервер | [MIT](licenses/DotNet-MIT.txt) · [Исходная лицензия EF Core 10.0.16](https://github.com/dotnet/efcore/blob/v10.0.16/LICENSE.txt) |
| SQLitePCLRaw | 2.1.14, пакеты `bundle_e_sqlite3`, `core`, `provider.e_sqlite3` и `lib.e_sqlite3` | Copyright 2014-2024 SourceGear, LLC. [Apache-2.0](licenses/Apache-2.0.txt) · [Уведомления исходной ветки v2](licenses/SQLitePCLRaw-v2-Upstream-Notice.txt) · [Пакет SQLitePCLRaw 2.1.14](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.14) |
| SQLite | Движок в нативном `e_sqlite3` из SQLitePCLRaw | Общественное достояние. [Заявление авторов SQLite](https://www.sqlite.org/copyright.html) |
| BlazorDebugProxy, Roslyn, Microsoft.FileFormats, Microsoft.SymbolStore и Microsoft.NET.WebAssembly.Webcil | Отладочные DLL, поставленные с `Microsoft.AspNetCore.Components.WebAssembly.Server` 10.0.16 и его WebAssembly-зависимостями | [MIT](licenses/DotNet-MIT.txt) · [Roslyn](https://github.com/dotnet/roslyn/blob/main/License.txt) · [.NET Diagnostics](https://github.com/dotnet/diagnostics/blob/main/LICENSE.TXT) |
| Newtonsoft.Json | 13.0.3, DLL в `BlazorDebugProxy` | Copyright (c) 2007 James Newton-King. [MIT 13.0.3](licenses/Newtonsoft.Json-MIT.txt) · [Исходная лицензия 13.0.3](https://github.com/JamesNK/Newtonsoft.Json/blob/13.0.3/LICENSE.md) |

В метаданных пакетов Microsoft указано «© Microsoft Corporation. All rights reserved.». Приложенный MIT-текст содержит уведомление .NET Foundation and Contributors.

## Происхождение файлов лицензий

| Файл | Источник оригинала |
|---|---|
| [DotNet-MIT.txt](licenses/DotNet-MIT.txt), [DotNet-WASM-ThirdPartyNotices.txt](licenses/DotNet-WASM-ThirdPartyNotices.txt) | `LICENSE.TXT` и `THIRD-PARTY-NOTICES.TXT` из восстановленного `Microsoft.NETCore.App.Runtime.Mono.browser-wasm` 10.0.16. |
| [AspNetCore-Blazor-ThirdPartyNotices.txt](licenses/AspNetCore-Blazor-ThirdPartyNotices.txt) | `THIRD-PARTY-NOTICES.txt` из `Microsoft.AspNetCore.Components.WebAssembly.Server` 10.0.16. Содержимое совпадает с уведомлениями `Microsoft.AspNetCore.Components.WebAssembly` и `Microsoft.JSInterop.WebAssembly` той же версии. |
| [AspNetCore-SignalR-ThirdPartyNotices.txt](licenses/AspNetCore-SignalR-ThirdPartyNotices.txt) | `THIRD-PARTY-NOTICES.TXT` из `Microsoft.AspNetCore.SignalR.Client` 10.0.16. Такой же файл содержат `Microsoft.AspNetCore.Http.Connections.Client` и `Microsoft.AspNetCore.SignalR.Client.Core` той же версии. |
| [DotNet-Extensions-ThirdPartyNotices.txt](licenses/DotNet-Extensions-ThirdPartyNotices.txt) | `THIRD-PARTY-NOTICES.TXT` из `Microsoft.Extensions.DependencyModel` 10.0.16. Содержимое совпадает с файлами уведомлений восстановленных пакетов Extensions и ILLink 10.0.16. |
| [Apache-2.0.txt](licenses/Apache-2.0.txt) | Полный стандартный Apache-2.0, совпадающий с `LICENSE.TXT` в исходном теге [SQLitePCLRaw v2.1.11](https://github.com/ericsink/SQLitePCL.raw/blob/v2.1.11/LICENSE.TXT). В метаданных всех четырёх восстановленных пакетов 2.1.14 указан Apache-2.0. [Apache Software Foundation](https://www.apache.org/licenses/LICENSE-2.0) |
| [SQLitePCLRaw-v2-Upstream-Notice.txt](licenses/SQLitePCLRaw-v2-Upstream-Notice.txt) | Исходный `NOTICE.TXT` ветки v2 из тега [v2.1.11](https://github.com/ericsink/SQLitePCL.raw/blob/v2.1.11/NOTICE.TXT). В nupkg 2.1.14 отдельного NOTICE нет. Уведомление охватывает семейство SQLitePCLRaw, включая необязательные варианты нативной библиотеки. В комплект запуска вошёл `e_sqlite3` по указанному lock-графу. |
| [Newtonsoft.Json-MIT.txt](licenses/Newtonsoft.Json-MIT.txt) | Исходный `LICENSE.md` из тега [Newtonsoft.Json 13.0.3](https://github.com/JamesNK/Newtonsoft.Json/blob/13.0.3/LICENSE.md). |

## Средства разработки и проверки исходников

| Компонент | Версия | Назначение и лицензия |
|---|---|---|
| ASP.NET Core MVC Testing и TestHost | 10.0.16 | HTTP-интеграционные тесты, [MIT](licenses/DotNet-MIT.txt). |
| Microsoft.NET.ILLink.Tasks и Microsoft.NET.Sdk.WebAssembly.Pack | 10.0.16 | Задачи публикации клиента, [MIT](licenses/DotNet-MIT.txt). |
| xUnit v3 и Microsoft Testing Platform | xUnit v3.mtp-v2 4.0.2, Microsoft Testing Platform 2.5.1 | Тестовый проект, [Apache-2.0](licenses/Apache-2.0.txt) для xUnit, [MIT](https://github.com/microsoft/testfx) для Microsoft Testing Platform. [Пакет xUnit](https://www.nuget.org/packages/xunit.v3.mtp-v2/4.0.2) |

## Игровые ресурсы

Четыре концепта из docs/art и четыре игровых PNG из src/Lavka.Client/wwwroot/art созданы встроенным генератором изображений для этого проекта. Точные запросы, происхождение и контрольные суммы игровых PNG находятся в docs/art/runtime-prompts.json, docs/art/expansion-prompts.json и docs/art/runtime-manifest.json. Иллюстрации магазина и филиала используют исходный ларёк как визуальный референс. Бинарные изображения не скопированы из коммерческих игр. Изображения не являются скриншотами работающего приложения.

Интерфейс использует системный стек шрифтов. Загружаемые веб-шрифты и сторонний UI-набор в текущей версии отсутствуют. Исследовательские ссылки ведут на первоисточники; их полный текст в проект не копируется.

Необязательная ручная проверка GitHub Actions использует официальные actions/checkout, actions/setup-dotnet и actions/upload-artifact. Эти Actions не встроены в приложение и не требуются для его локального запуска. Версии и изученные первоисточники описаны в docs/verification/CI_GUIDE.md.
