> Снимок полного проектного замысла до реализации. Текущий объём исходников и результаты запуска указаны в [STATUS.md](../STATUS.md); будущие функции ниже не следует считать реализованными.

# Источники и границы их использования

Дата работы с материалами: 9 декабря 2026 года. Игровые настройки, пороги и баланс являются решениями проекта. Источники ниже обосновывают процесс и технические средства; они не подтверждают реалистичность вымышленных цен или спроса.

| Источник | Что изучено и как применено |
| --- | --- |
| [Исходное задание «От ларька до торговой сети»](https://docs.google.com/document/d/1mamWAVy6mM_5fkAgguWahiJb82t-c_co/edit) | Товары, деньги, покупатели, закупки, продажи, три стадии, операции, таблицы, большой поток, автоматизация, адаптация, сохранение и комплект сдачи. Требования сопоставлены с `06_ACCEPTANCE.md`. |
| Общие правила из сообщения пользователя | Бесплатная проверка, объяснимость адаптации, хранение и сброс, README, скриншоты и читаемая история AI. |
| [OpenAI — Agent orchestration](https://developers.openai.com/api/docs/guides/agents/orchestration) | Руководитель удерживает общий результат, ограниченные специалисты получают отдельные поручения. Применено разделение файлов, передача зависимостей и общая приёмка. |
| [OpenAI — Model selection](https://developers.openai.com/api/docs/guides/model-selection) | Выбор конфигурации соотносится с задачей и проверками. Использованы только доступные в среде имена моделей и допустимые параметры. |
| [OpenAI — Latest model guide](https://developers.openai.com/api/docs/guides/latest-model) | Учитывались рекомендации по сложным задачам и усилию рассуждения. Принятый запрос конфигурации не выдаётся за независимую телеметрию backend. |
| [Unity Learn — Creative Core: Prototyping](https://learn.unity.com/project/creative-core-prototyping) | Определение ядра опыта и проверка критичных функций до расширения. Использован процесс, а движок Unity не выбран. |
| [GDC Vault — Economic Balancing and Improved Monetization Through Clever Sink Design](https://www.gdcvault.com/play/1020524/Economic-Balancing-and-Improved-Monetization) | Прочитано открытое описание доклада о расходовании ресурсов и моделировании эффектов. Просмотр полного платного видео не заявляется. Реальные платежи в игру не добавляются. |
| [Game Accessibility Guidelines — Full list](https://gameaccessibilityguidelines.com/full-list/) | Управление темпом и альтернативы действиям с жёстким ограничением времени, читаемые состояния и удобные элементы управления. |
| [W3C — WCAG 2.2](https://www.w3.org/TR/WCAG22/) | Контраст, клавиатура, видимый фокус и адаптация контента. Соответствие всего будущего приложения ещё не проверено. |
| [Microsoft — .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) | Выбор поддерживаемого LTS для будущего C#-проекта; номер SDK и пакетов будет закреплён при сборке. |
| [Microsoft — TimeProvider overview](https://learn.microsoft.com/en-us/dotnet/standard/datetime/timeprovider-overview) | Абстракция управляемых часов и воспроизводимые временные проверки. |
| [Microsoft — SignalR .NET client](https://learn.microsoft.com/en-us/aspnet/core/signalr/dotnet-client?view=aspnetcore-10.0) | Обновление Blazor-клиента, состояния связи и восстановление соединения. Опрос HTTP спроектирован как дополнительный способ синхронизации. |
| [Microsoft — SQLite backup](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/backup) | Согласованная резервная копия через API SQLite; копирование одного активного файла с игнорированием WAL не принято. |
| [Microsoft — EF Core SQLite limitations](https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations) | Ограничения выбранного хранилища и учёт денежных значений целыми копейками. |
| [Microsoft — EF Core transactions](https://learn.microsoft.com/en-us/ef/core/saving/transactions) | Атомарность денежного/товарного изменения, журнала и курсора. |
| [Microsoft — Integration tests in ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-10.0) | План интеграционных тестов HTTP и хранилища, без заявления об их нынешнем выполнении. |

В проектных документах используются обычные гиперссылки, чтобы источники сохранялись при переносе комплекта в приватный репозиторий. Закрытые материалы вакансии и личные данные не включены. Точные запросы генерации находятся в `art/generation_prompts_used.md` и не являются научными или техническими источниками.
