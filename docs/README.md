# Карта материалов

- [STATUS.md](STATUS.md) — актуальный статус исходников и обязательных проверок.
- [TEAM.md](TEAM.md) — фактические роли, инструкции и взаимодействие агентов.
- [IMPLEMENTATION_CONTRACT.md](IMPLEMENTATION_CONTRACT.md) — контракт текущего кода.
- [research/PROFESSIONAL_PRACTICES.md](research/PROFESSIONAL_PRACTICES.md) — изученные первоисточники и решения проекта.
- [verification/MANUAL_ACCEPTANCE.md](verification/MANUAL_ACCEPTANCE.md) — ещё не пройденная приёмка запуска.
- [verification/INDEPENDENT_REVIEW.md](verification/INDEPENDENT_REVIEW.md) — выполненное независимое чтение и отдельные проверки.
- `design/` — снимок полного проектного замысла до реализации, а не список текущих функций.
- `config/`, `verification/economy_model.py` — исходные параметры и отдельная предварительная Python-модель.
- `art/`, `ui/` — концепт-арты, кликабельный демонстрационный макет и точные запросы генерации.

Основная инструкция запуска находится в корневом [README.md](../README.md). Изменение файла `docs/config/economy.json` не изменяет C#-игру: сервер читает свой `src/Lavka.Server/Data/economy.json`. Копия в документации нужна для воспроизведения проектной модели.
