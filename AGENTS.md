# ConsystoNesting — правила проекта

Общие ограничения (работа, карантин `D:\_trash_*`, запрет на самовольные `commit`/`push`, незавершение живых программ, PS 5.1) заданы в корневом `D:\PROJECTS\AGENTS.md`. Ниже — инварианты ядра и сборочного контура **Consysto Nesting**.

## 1. Углы и зеркалирование

- **`RotationStepDegrees >= 90` — строго ортогонально (`0/90/180/270°`).** Вызовы `ContourPocketRefiner`, `ContourGroupSearch`, `AdaptiveAlnsSearch`, `GlobalNestingSearch` и `TryLayout` не должны добавлять неортогональные углы при выбранном пользователем шаге `90°`.
- **Coarse-to-Fine и выравнивание кромок** (`AdaptiveAngleHelper`) включаются только при `RotationStepDegrees < 90` (`45°`, `30°`, `15°`, `1° / Любой`).
- **Защита от 360-угольного перебора при `1°`:** запрещено строить сетки через `Enumerable.Range(0, 360 / step)`. Грубый шаг всегда `>= 15°` + доминантные углы длинных кромок, а локальное уточнение до `1°` (`GetFineRefinementAngles`) запускается точечно только для непрямоугольных деталей (`!IsNearRectangular`).
- **`AllowAutoMirror`:** строго уважать флаг каждой детали; для почти-прямоугольных деталей (`FillRatio >= 0.96`) зеркалирование и лишние повороты (`180/270°`) отсекаются для сохранения скорости.

## 2. Деловые остатки и окна рамок

- **Порог делового окна:** эвакуация мелочи из окна рамки (на том же листе в `EvacuateSpoiledWindows` или на следующий лист в `RescueLargeFrameWindowsAcrossSheets`) допустима только если фактический вписанный прямоугольник свободного окна не меньше `MinimumRemnantDimensionMm × MinimumRemnantDimensionMm` (по умолчанию `100 × 100 мм`). Узкие щели не трогать.
- **Мёртвое поле у края листа (`< 100 мм`):** полосы справа/сверху шириной `< 100 мм` не образуют делового остатка; их разрешено включать в рабочую область для выселения мелочи из крупных окон без расширения габарита за деловую полосу.
- **Межлистовой перенос из окна:** не имеет права увеличивать число листов (`Sheets.Count`) и допускается только при прохождении `LayoutSafety.ValidateAll` и чистом приросте площади окна `>= 1.45×` от потерянной площади деловой полосы хвостового листа.

## 3. Производительность, метрики и целостность данных

- **Разделение `Objective` и `EffectiveScore`:**
  - Во внутренних горячих циклах (`GlobalNestingSearch.Fitness`, `AdaptiveAlnsSearch.Refine`, `ContourGroupSearch.Refine`) **запрещено** вызывать `NestingQuality.EffectiveScore` — он запускает `Clipper.Difference` и гистограммный скан на каждом кандидате, замедляя поиск в ~100× и ломая контракт тестов `after.Objective <= before.Objective`. Внутри циклов использовать быстрый `NestingQuality.Measure(...).Objective`.
  - `EffectiveScore` применять только на границах макро-этапов (`IrregularNestingOptimizer`) и при финальном отборе топ-элит / межлистовых доводках.
- **Жёсткий контроль дедлайнов:** все подэтапы (`pairedDeadline`, `RepackDonorSheetsIfBetter`, `TryPairwiseInterlockPack`, фазы `RemnantOrientationRefiner.CapRemaining`) обязаны проверять общий `Stopwatch` и оставшийся бюджет без допусков `+2s` сверх лимита.
- **Префильтры полостей:** в фильтры «сплошных прямоугольников» (`solidBounds` в `ContourPocketRefiner.MigrateAcrossSheets` и аналогах) относить только реально прямоугольные детали (`FillRatio >= 0.94`); иначе блокируются zipper-сцепки `0°/180°` деталей со скосами и парные вложения тонких Г-деталей. Повторное добавление перенесённых деталей в `solidBounds` — только по тому же порогу `FillRatio >= 0.94`.
- **Идентификаторы и ссылки:**
  - Словари по `PartDefinition` всегда создавать с `ReferenceEqualityComparer.Instance` (копии деталей могут совпадать по полям record).
  - При `Copy/Paste` в `LayoutEditorView` и `Save/Load` в `NestingProjectStore` гарантировать уникальность `NestingPlacement.Id` (мягко перегенерируя дубли при загрузке старых `.cnest`).

## 4. Сборка, проверки и установка

- **Не завершать** работающий `Consysto.Nesting.Desktop`; проверять `Get-Process Consysto.Nesting.Desktop` перед публикацией.
- **Публикация** в `C:\Users\egorc\AppData\Local\Programs\Consysto Nesting\` выполняется как self-contained `win-x64` без `--no-restore`:
  `dotnet publish src\Consysto.Nesting.Desktop\Consysto.Nesting.Desktop.csproj -c Release -r win-x64 --self-contained true -o 'C:\Users\egorc\AppData\Local\Programs\Consysto Nesting'`
- **Обязательный прогон после правок:**
  1. `dotnet build ConsystoNesting.sln -c Release --no-restore` (`0` ошибок);
  2. `Consysto.Nesting.Smoke` (все `770+` проверок `PASS`);
  3. `Consysto.Nesting.UiSmoke` (подавать 1-детальный валидный DXF с `$INSUNITS=4` и слоем `CUT`, чтобы не блокировался диалогом слоёв и не выходил за лист при перетаскивании);
  4. `tools\smoke-startup.ps1` и `git diff --check`.
- Для экспериментов и бенчмарков папки `D:\РАБОТА` открывать **строго только для чтения**.
