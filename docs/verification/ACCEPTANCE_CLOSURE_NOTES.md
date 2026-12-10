# Дополнительная серверная приёмка «Лавки»

На Debian 13 x86-64 с .NET SDK 10.0.405 целевая Release-сборка завершилась без ошибок и предупреждений. Прошли все 5 дополнительных тестов через HTTP с реальными временными SQLite-файлами. Последний целевой прогон занял 8,364 с. Продуктовые файлы и критерии реестра в этом пакете не менялись.

| Требования | Выполненная проверка | Наблюдение |
|---|---|---|
| REQ-02, REQ-17 | `ClosureBothProgressionTransitionsRejectExactlyOneUnmetCondition` | В управляемой экономике отдельно не хватало одного завершённого дня для магазина и одного прибыльного дня магазина для филиала. Оба отказа `422` указали недостающий порог. После выполнения порога обе команды прошли, а повтор каждого `CommandId` сохранил одну проводку расхода. Ранее `DefaultKioskGrowsThroughBothHttpTransitionsAndKeepsIndependentStoreStateOnRestart` подтвердил само развитие на штатном балансе. |
| REQ-04, REQ-11 | `ClosureNetworkReportReconcilesAllMoneyFlowsAndWithdrawalRespectsCashLimit` | Один отчёт сети охватил поставку, продажи, тариф, изъятие и перевод. В нём 54 строки, на конец 4 510 ₽, прибыль 1 000 ₽. SQL подтвердил кассы обеих точек, себестоимость, остатки и движение кошелька. После резерва свободная сумма к изъятию равнялась нулю при оставшейся прибыли 990 ₽. Отказ даже на 1 копейку показал лимит 0 ₽ и сохранил кассы, кошелёк и журнал. |
| REQ-14, REQ-38, REQ-39 | `ClosureRestoredBasketAndOrderResolveOnceAndDeliveryPrecedesSameMinuteRule` | После перезапуска сохранённая корзина получила один чек по согласованной цене 80 ₽ и единственную запись исхода спроса. Устаревшая правка цены вернула `409`, новая HTTP-выборка показала действующую цену 81 ₽. На отметке 08:30 единственная поставка четырёх единиц уже учитывалась правилом. Оно увидело 9 на полке и 0 в пути, новый заказ не потребовался. Проверка новой цены выполнялась через HTTP. |
| REQ-16, REQ-34 | `ClosureDebtReportAndRecoveryUseOneContinuousHttpWorld` | Отчёт за день 1 разделил начисленные 220 ₽, разовую уплату 128 ₽ и долг 92 ₽. На складе оставались 38 единиц стоимостью 1 320 ₽, себестоимость продаж равнялась нулю. После приостановки старая поставка пришла, день 2 не начислил новый тариф. Подработка дала 600 ₽ и отдельно погасила 92 ₽ долга, оставшиеся 508 ₽ доступны к расходованию. Торговля возобновилась после явной команды. |
| REQ-28, REQ-32 | `ClosureLocalTimezoneDoesNotAffectReplayAndDifferentSeedChangesActualDemand` | Смена локального часового пояса TimeProvider с UTC на UTC+09:00 в середине смены сохранила UTC, торговый курсор, кассу, прогноз и полный SHA-256 истории. При одинаковой начальной экономике и том же интервале seed 4815 дал 196 строк событий спроса, а seed 4816 — 224. Сравнивались время, товар, исход и количество без идентификаторов корзин. |

## Воспроизведение целевого прогона

Команды выполняются из корня проекта после восстановления пакетов. На проверенном хосте SDK выбран по `global.json`. Совместимый режим MSBuild использует исходные Microsoft-задачи внутри процесса.

```bash
dotnet build tests/Lavka.Tests/Lavka.Tests.csproj -c Release --no-restore \
  -m:1 -p:UseSharedCompilation=false \
  "-p:CustomBeforeMicrosoftCommonTargets=$PWD/scripts/verify-inprocess.targets"

env Logging__LogLevel__Default=Warning \
  dotnet tests/Lavka.Tests/bin/Release/net10.0/Lavka.Tests.dll \
    --filter 'FullyQualifiedName~Closure' --output Detailed --no-ansi \
    --progress off --show-live-output on --report-xunit-xml \
    --report-xunit-xml-filename closure-tests.xml --results-directory ../analysis/closure-results
```

Фактические журналы целевого прогона записаны в `../analysis/closure-build.log` и `../analysis/closure-tests.log`, отчёт xUnit — в `../analysis/closure-results/closure-tests.xml`. Это результаты целевых тестов. Результат общего прогона и браузерные проверки выпуска фиксируются своими протоколами.
