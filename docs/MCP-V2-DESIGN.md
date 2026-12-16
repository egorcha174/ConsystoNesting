# Consysto Nesting — архитектура MCP v2

Дата: 15.12.2026  
Базовая версия: `0.5.11`  
Статус: реализовано (Этапы 1–4 завершены).

## 1. Цели MCP v2

MCP-сервер `Consysto.Nesting.Mcp` должен обеспечивать полноценный рабочий цикл нестинга для агентов (Claude, Codex, Cursor, Antigravity) и автоматизации расчётов:
1. **Полный рабочий цикл:** загрузка и сохранение проектов (`.cnest`, `.lxds`, `.nsp`), импорт DXF / папок с DXF / листовых Inventor IPT, управление параметрами деталей и листа, запуск алгоритмов раскроя («Быстрая», «Оптимизировать», «На листы»), расчёт производственных метрик и стоимости, экспорт готовых файлов.
2. **Умная доводка раскладки:** пакетные изменения (`experiment_batch_set`), перенос деталей между листами (`sheetIndex`), добавление/очистка листов, визуальный рендер листа в PNG/SVG для самопроверки агентом и наглядный переключаемый предпросмотр «Предложение / Текущая» в окне Desktop.
3. **Интеграция с КП и «Заказами»:** фоновый расчёт папки DXF по группам `материал × толщина` с выдачей листов, остатков и сметы (`estimate_folder_quote`).
4. **Продуктовая поставка:** включение `Consysto.Nesting.Mcp.exe` в установщик NSIS (общий .NET 10 runtime с Desktop) и вкладка «MCP / ИИ» в настройках приложения с копированием готовых конфигов.

---

## 2. Гибридный режим работы: `auto` / `desktop` / `headless`

Один общий роутер операций поверх `LayoutWorkspace` и `Consysto.Nesting.Core`:
- **`auto` (по умолчанию):** если запущено окно `Consysto.Nesting.Desktop` и MCP-мост включён — сервер подключается к живому окну по per-user named pipe (`Consysto.Nesting.Session.<SessionId>`). Если окно закрыто — автоматически поднимает локальную in-process **headless-сессию** внутри `Consysto.Nesting.Mcp`.
- **`desktop`:** принудительная работа только с открытым окном (если окно закрыто — возвращается понятная ошибка с подсказкой).
- **`headless`:** принудительная работа в изолированной фоновой сессии, даже если окно Desktop открыто (полезно для пакетного расчёта КП по папке DXF без вмешательства в текущую работу оператора).

В headless-режиме сервер:
- читает пользовательские настройки из `%LOCALAPPDATA%\Consysto\Nesting\ui-settings.json` (прайс-лист резки, плотности материалов, скорости, параметры остатков и CAM);
- проверяет ту же лицензию `ConsystoStore` (`%APPDATA%\Consysto\licenses\nesting.lic`).

---

## 3. Модель безопасности, подтверждений и лицензирования

### Лицензирование (единое правило для Desktop и Headless)
- Инспекция, чтение состояния, геометрии, конфликтов, истории и `get_status` открыты всегда.
- Мутирующие операции, эксперименты, оптимизация, экспорт и `estimate_folder_quote` требуют действующей лицензии или пробного периода.

### Подтверждение изменений
- **В открытом окне (по умолчанию — защищённый режим):**
  - Чтение, расчёт сметы/производства, рендер превью и экспорт в *новые* файлы выполняются сразу.
  - Правки открытой раскладки агент выполняет в приватной копии (`experiment_*`) и отправляет оператору через `propose_experiment`.
  - В окне появляется баннер `#proposalBanner` с комментарием `note`, дельтой метрик, счётчиком изменённых деталей и переключателем канвы **«Показать текущую / Показать предложение»** (с подсветкой изменённых деталей).
  - Изменение живой раскладки происходит только после нажатия **«Применить»** с повторной проверкой `RevisionId` (защита от stale-конфликта).
- **Опция прямого управления (в Настройки → MCP, выключена по умолчанию):**
  - При включённом тумблере «Разрешить прямое управление раскладкой» агент может импортировать детали, запускать расчёт и редактировать лист напрямую.
  - Перед каждой прямой правкой сохраняется Undo-снимок (`Ctrl+Z`) и пишется запись в журнал.
- **Файловая безопасность:**
  - Исходные DXF/IPT никогда не модифицируются.
  - Экспорт не перезаписывает существующий файл без явного флага `overwrite=true`.
  - Производственный экспорт (`dxf`, `lxds`, `nsp`) по-прежнему блокируется при наличии геометрических конфликтов (`LayoutSafety.ValidateAll`).

---

## 4. Набор инструментов MCP v2 (6 групп)

### Группа 1. Статус и режим
- `get_status` — активный режим (`desktop` / `headless`), версия, статус лицензии, текущий проект, `RevisionId`, занятость оптимизатора, флаг прямого управления.
- `set_mode(mode="auto"|"desktop"|"headless")` — переключение режима работы сервера.

### Группа 2. Проекты, импорт и параметры
- `open_project(path)` — загрузка `.cnest`, `.lxds`, `.nsp`.
- `save_project(path, overwrite=false)` — сохранение `.cnest`.
- `import_parts(paths[], recursive?, mergeIdentical?, mergeAllLayersToCut?, parseFileNames?, defaultMaterial?, defaultThicknessMm?)` — импорт DXF, папок с DXF и листовых Inventor IPT.
- `update_part(partIndex? | all=true, quantity?, material?, thicknessMm?, allowAutoMirror?, bendsCount?)` — изменение метаданных деталей (`set_mirror_permission` сохраняется как алиас).
- `remove_parts(partIndices[] | clearAll=true)` — удаление деталей или очистка сессии.
- `set_sheet_options(widthMm?, heightMm?, gapMm?, marginMm?, reserveRightMm?, rotationStepDeg?, minRemnantMm?)` — изменение параметров листа.

### Группа 3. Раскрой и оптимизация
- `run_nesting(mode="optimize"|"fast"|"kit_fill", budgetSeconds=15, targetSheets?, maxKits?, asProposal?, note?)` — запуск «Оптимизировать», «Быстрая» или «На листы» (`KitSheetFillOptimizer`).
- `cancel_nesting()` — отмена активной оптимизации.
- `reset_kit_quantities()` — возврат исходных количеств комплекта.

### Группа 4. Инспекция и визуальный контроль
- `get_session`, `get_geometry`, `get_conflicts`, `get_history`, `evaluate_layout` — инспекция состояния, контуров, конфликтов, журнала и метрик (включая параметры `0.5.11`: материал/толщина, полоса справа, режим «На листы»).
- `render_sheet(sheetIndex=0, format="png"|"svg", source="live"|"proposal"|"experiment", experimentId?, widthPx=1400, showPartNumbers=true, showRemnants=true, showConflicts=true, outputPath?)` — рендер листа в PNG (для визуального анализа агентом) или SVG.

### Группа 5. Песочница и эксперименты
- `experiment_create` — создание глубокой копии живой раскладки (до 8 копий, TTL 30 мин, сохранение метаданных и графики листов).
- `experiment_move`, `experiment_rotate`, `experiment_mirror` — относительные групповые операции.
- `experiment_set_placement(..., sheetIndex?)` — абсолютная постановка экземпляра, включая перенос на другой лист (с автосозданием недостающих листов).
- `experiment_batch_set(experimentId, placements[])` — атомарная пакетная перестановка произвольного числа деталей (в том числе между листами) с полным откатом при ошибке.
- `experiment_add_sheet(experimentId, material?, thicknessMm?)` — добавление пустого листа в эксперимент.
- `experiment_remove_empty_sheets(experimentId)` — удаление пустых листов (оставляя минимум 1) с переиндексацией.
- `experiment_evaluate`, `experiment_discard`, `propose_experiment`.

### Группа 6. Производство, смета, экспорт и КП
- `get_production_report` — отчёт `ProductionAnalysis.BuildReport` (массы, прямоугольные остатки, длина реза/гравировки, врезки, время, процент отхода).
- `calculate_cost(...)` — расчёт сметы `CostCalculator.Calculate` по настройкам прайса или переданным ставкам.
- `export_files(format="dxf"|"lxds"|"nsp"|"xlsx_production"|"xlsx_cost"|"xlsx_numbering"|"png", outputDir, ...)` — экспорт производственных файлов и отчётов.
- `estimate_folder_quote(folderPath, sheetWidthMm?, sheetHeightMm?, gapMm?, marginMm?, budgetSeconds=15, recursive=false, exportDir?)` — пакетный расчёт КП по папке DXF с группировкой по `материал × толщина`.

---

## 5. Дорожная карта (4 этапа)

1. **[x] Этап 1 — Стабилизация моста + превью предложений + batch/sheet-transfer:**
   потокобезопасный IPC в `MainForm` (UI-маршалинг), визуальное переключение «Предложение / Текущая» и показ `note` на канве WebView2, перенос между листами, `experiment_batch_set`, `experiment_add_sheet`, `experiment_remove_empty_sheets`.
2. **[x] Этап 2 — Гибрид Desktop/Headless + полный цикл раскроя:**
   расширение `NestingRouter`, in-process headless-хост с `ui-settings.json` и лицензированием, инструменты проектов, импорта DXF/IPT, правки деталей/листа и запуска оптимизации / «На листы».
3. **[x] Этап 3 — Визуальный рендер + производство/смета + экспорт + комбайн КП:**
   `render_sheet` (PNG/SVG), `get_production_report`, `calculate_cost`, `export_files`, `estimate_folder_quote`.
4. **[x] Этап 4 — Вкладка «MCP» в настройках UI + поставка в NSIS + тесты и документация:**
   вкладка «MCP / ИИ» в Caramel UI с копированием конфигов, публикация `Consysto.Nesting.Mcp.exe` в установщике, сквозные проверки и актуализация `docs/MCP-BRIDGE.md`.
