# Consysto Nesting — MCP Bridge v2 (0.5.11)

Дата: 15.12.2026

`Consysto.Nesting.Mcp.exe` — гибридный stdio MCP-сервер (ModelContextProtocol 2.4.0, 33 инструмента). Он работает как с живым окном `Consysto.Nesting.Desktop`, так и автономно в `headless`-режиме без GUI.

## Архитектура и режимы

```
ИИ-клиент (Claude / Codex / Cursor / Antigravity)
        │  MCP stdio (JSON-RPC)
        ▼
Consysto.Nesting.Mcp.exe  (auto / desktop / headless)
   ├── desktop  ──▶ per-user named pipe ──▶ Consysto.Nesting.Desktop (UI-маршалинг)
   └── headless ──▶ in-process LayoutWorkspace + NestingUserSettingsLoader + McpLicenseGate
```

- **`auto` (по умолчанию):** если открыто окно `Consysto.Nesting.Desktop` и в настройках включён MCP-мост, запросы идут в окно по named pipe `Consysto.Nesting.Session.<SessionId>`. Если окно закрыто — сервер автоматически поднимает изолированную `headless`-сессию с настройками из `%LOCALAPPDATA%\Consysto\Nesting\ui-settings.json`.
- **`--desktop` / `set_mode("desktop")`:** только открытое окно Desktop.
- **`--headless` / `set_mode("headless")`:** всегда изолированная сессия (удобно для фонового расчёта КП по папке DXF, не мешая оператору).
- **`--pipe <name>`:** явное имя канала (для нескольких экземпляров или тестов).

## Безопасность, подтверждение и лицензирование

- **Лицензирование (`ConsystoStore`):** единое правило для Desktop и Headless (`%APPDATA%\Consysto\licenses\nesting.lic`, офлайн ECDSA P-256). Чтение, статус, инспекция и рендер открыты всегда; импорт, правки, оптимизация, экспорт и `estimate_folder_quote` требуют действующей лицензии или пробного периода.
- **Защита открытой раскладки:** в окне Desktop по умолчанию прямые правки отключены — агент работает в приватной копии `experiment_*` и отправляет вариант через `propose_experiment` (или `run_nesting` с `asProposal=true`). Оператор видит баннер с комментарием `note`, может переключать вид канвы **«Показать текущую / Показать предложение»** и нажимает **«Применить»** или **«Отклонить»**.
- **Прямое управление (опция):** в `Настройки → MCP / ИИ` можно включить «Разрешить прямое управление раскладкой» (с сохранением Undo-истории для `Ctrl+Z`).
- **Файлы:** исходные DXF/IPT никогда не изменяются; экспорт не перезаписывает файлы без `overwrite=true`; производственные форматы (`dxf`/`lxds`/`nsp`) блокируются при геометрических конфликтах.

## Инструменты MCP (33 шт.)

### 1. Статус и режим
| Инструмент | Описание |
|---|---|
| `get_status` | Режим (`auto`/`desktop`/`headless`), активная цель, лицензия, флаг занятости, ревизия, параметры листа |
| `set_mode` | Переключение цели: `auto`, `desktop` или `headless` |

### 2. Проекты, импорт и параметры
| Инструмент | Описание |
|---|---|
| `open_project` | Открыть `.cnest`, `.lxds` или `.nsp` |
| `save_project` | Сохранить проект в `.cnest` (`overwrite`, `allowDraft`) |
| `import_parts` | Импорт DXF, папок с DXF/IPT и листовых Inventor `.ipt` (с разбором имён файлов и слиянием дубликатов) |
| `update_part` | Изменить количество, материал, толщину, зеркалирование и число гибов (`partIndex` или `all=true`) |
| `remove_parts` | Удалить детали по индексам или очистить проект (`clearAll=true`) |
| `set_sheet_options` | Размер листа, зазор, отступ, полоса справа `reserveRightMm`, шаг угла (`90/45/30/15/1`), мин. остаток |

### 3. Раскрой и оптимизация
| Инструмент | Описание |
|---|---|
| `run_nesting` | Запуск `optimize` (NFP/GA/ALNS), `fast` (полка) или `kit_fill` («На листы»); в Desktop при существующей раскладке без прямого управления отправляет предложение |
| `cancel_nesting` | Мгновенная отмена активного расчёта (обслуживается конкурентно по pipe) |
| `reset_kit_quantities` | Возврат количеств деталей к 1 комплекту после `kit_fill` |

### 4. Инспекция и визуальный контроль
| Инструмент | Описание |
|---|---|
| `get_session` | Полный снимок сессии: ревизия, детали, размещения со стабильными `Guid`, конфликты, оценка, ожидающее предложение |
| `get_geometry` | Сэмплированные контуры деталей и трансформации размещений |
| `get_conflicts` | Список конфликтов (`overlap`, `gap`, `outside`, `unverifiable`, `options`) |
| `get_history` | Журнал операций с ревизиями и метриками до/после |
| `evaluate_layout` | Метрики раскладки: листы, заполнение %, конверт, деловые остатки, длина реза |
| `render_sheet` | Рендер листа в `png` (возвращает текст + `ImageContentBlock` `image/png`) или `svg` из `live`, `proposal` или `experiment` |

### 5. Песочница и эксперименты
| Инструмент | Описание |
|---|---|
| `experiment_create` | Создать приватную копию раскладки (до 8 копий, TTL 30 мин) |
| `experiment_move` | Сдвиг размещений на `(dx, dy)` мм |
| `experiment_rotate` | Поворот группы или индивидуально на `degrees` |
| `experiment_mirror` | Зеркальное отражение (при разрешении на детали) |
| `experiment_set_placement` | Абсолютная установка `(x, y, angle, mirrored, sheetIndex?)` |
| `experiment_batch_set` | Атомарная пакетная перестановка с переносом между листами и откатом при любой ошибке |
| `experiment_add_sheet` | Добавить пустой лист в эксперимент |
| `experiment_remove_empty_sheets` | Удалить пустые листы (оставляя минимум 1) и переиндексировать |
| `experiment_evaluate` | Проверка конфликтов и метрик копии |
| `experiment_discard` | Удалить копию эксперимента |
| `propose_experiment` | Отправить проверенный вариант оператору с проверкой `expectedRevision` и комментарием `note` |
| `set_mirror_permission` | Разрешить/запретить автозеркалирование (алиас совместимости) |

### 6. Производство, смета, экспорт и КП
| Инструмент | Описание |
|---|---|
| `get_production_report` | Отчёт `ProductionAnalysis`: площади, массы, прямоугольные остатки, длины CUT/ENGRAVE, врезки, время |
| `calculate_cost` | Смета `CostCalculator` по прайсу пользователя или переданным ставкам/наценкам/НДС |
| `export_files` | Экспорт `dxf`, `lxds`, `nsp`, `xlsx_production`, `xlsx_cost`, `xlsx_numbering`, `png`, `svg` |
| `estimate_folder_quote` | Изолированный расчёт КП по папке DXF/IPT (группировка `материал × толщина`, раскрой, отчёт, смета и опциональный экспорт) |

## Подключение клиентов

Актуальные пути и готовые фрагменты конфигурации можно скопировать прямо в программе: **Настройки → MCP / ИИ**.

- **Claude Desktop / Cursor (JSON):**
```json
{
  "mcpServers": {
    "consysto-nesting": {
      "command": "C:\\Users\\<user>\\AppData\\Local\\Programs\\Consysto Nesting\\Consysto.Nesting.Mcp.exe"
    }
  }
}
```

- **Codex (`config.toml`):**
```toml
[mcp_servers.consysto-nesting]
command = "C:\\Users\\<user>\\AppData\\Local\\Programs\\Consysto Nesting\\Consysto.Nesting.Mcp.exe"
```

- **Автономный headless-режим (без окна):** добавить `"args": ["--headless"]`.
