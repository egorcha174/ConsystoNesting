# Consysto Nesting — индекс проекта

Последнее обновление: 2026-12-03. Актуальная тестовая версия: **Preview 0.1.58**.

## Быстрый вход

| Документ | Назначение |
|---|---|
| [Рабочее резюме 2026-12-03](WORK-SUMMARY-2026-12-03.md) | Что сделано, проверки, ограничения и ближайший план |
| [Карта архитектуры](Architecture.md) | Слои приложения, проекты решения, потоки данных и границы ответственности |
| [Inventor Adapter](INVENTOR-ADAPTER.md) | Импорт листовых IPT, безопасность COM-процесса и ограничения |
| [MCP Bridge](MCP-BRIDGE.md) | MCP-инструменты, IPC, эксперименты и подтверждение оператором |
| [Release 0.1.58](RELEASE-v0.1.58.md) | Импорт Inventor IPT и проверка сборки |
| [Release 0.1.57](RELEASE-v0.1.57.md) | Производственные метрики, остатки и XLSX-отчёт |
| [QA 2026-11-19](QA-2026-11-19.md) | Ранний QA-срез и диагностика DXF |
| [Third-party notices](../THIRD-PARTY-NOTICES.md) | Лицензии сторонних компонентов |

## Структура репозитория

- `src/Consysto.Nesting.Core` — доменная модель, геометрия, DXF, оптимизация, проверка, `.cnest`, графика листа, производственный анализ и отчёты.
- `src/Consysto.Nesting.Desktop` — WinForms/WebView2 UI, импорт, ручное редактирование, настройки, визуализация и экспорт.
- `src/Consysto.Nesting.InventorBridge` — отдельный Windows COM worker для экспорта развёрток из IPT.
- `src/Consysto.Nesting.Ipc` — протокол и транспорт команд между Desktop и MCP.
- `src/Consysto.Nesting.Mcp` — MCP-сервер для чтения раскладки и безопасных экспериментов.
- `tests/Consysto.Nesting.Smoke` — Core, геометрические, persistence и экспортные проверки.
- `tests/Consysto.Nesting.UiSmoke` — UI/WebView2 и сценарии ручного редактирования.
- `tools` — smoke-скрипты и вспомогательные инструменты.
- `docs` — архитектура, эксплуатационные заметки, QA и release notes.
- `build/preview-*` — локальные опубликованные сборки; актуальная тестовая папка `build/preview-0.1.58`.

## Основные команды проверки

```powershell
dotnet build ConsystoNesting.sln -c Release --no-restore -v:q
dotnet run --project tests/Consysto.Nesting.Smoke -c Release
# UI Smoke требует путь к корректному DXF:
dotnet run --project tests/Consysto.Nesting.UiSmoke -c Release -- <path-to-dxf>
.\tools\smoke-startup.ps1 -Exe .\build\preview-0.1.58\Consysto.Nesting.Desktop.exe
git diff --check
```

## Текущая готовность

- Контурный Nesting, ручное редактирование, `.cnest`, DXF/LXDS, графика листа и XLSX-производственный отчёт реализованы в техническом preview.
- Импорт листовых Inventor IPT подключён к обычному диалогу/drag-and-drop; реальный экспорт проверен отдельно. Сквозной пользовательский UI→раскладка тест ещё требуется.
- IAM, SolidWorks и КОМПАС как полноценные адаптеры не считать готовыми только на основании регистрации CAD API.
- Это технический preview, не CAM-сертифицированная система.

Подробности: [рабочее резюме](WORK-SUMMARY-2026-12-03.md).
