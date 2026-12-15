# Редактор Markdown (CodeMirror 6)

Исходник редактора хранится в `flow-editor.src.js`. Браузер загружает
[`flow-editor.js`](../../Flow.Api/wwwroot/js/flow-editor.js) при первом открытии редактора.
Готовый файл хранится в Git, поэтому для запуска Flow через `dotnet run` Node не нужен.

Версии зависимостей зафиксированы в `package.json` и `package-lock.json`.
Локальная сборка, CI и стадия `editor` в [Dockerfile](../../Flow.Api/Dockerfile) запускают
одну команду `npm run bundle`. Docker кладёт собранный файл в `wwwroot/js` хоста Flow.Api.

## Пересборка

Для обновления бандла выполните в этом каталоге с Node 22

```bash
npm ci
npm run build
```

`npm run check` проверяет, что Git отслеживает файл, затем собирает копию в `node_modules/.cache`
и сравнивает её с файлом Flow.Api без перезаписи. CI выполняет эту проверку до сборки образа.
После правки исходника или зависимостей обновите бандл и включите его в те же изменения.

Размер бандла около 495 КиБ (170 КиБ после gzip). После пересборки проверьте набор текста, панель инструментов,
`Ctrl+B/I/K`, `Ctrl+Enter`, автодополнение `@`, `Esc` при открытом списке упоминаний.

## Обновление CodeMirror

Версии подняты точечно (`npm install @codemirror/view@latest` и так далее), потом `npm run build` и прогон
по списку выше. Наружу торчит `window.flowEditor` — набор операций, который вызывает `MarkdownEditor.razor`
через `Services/BrowserInterop.cs`: `mount`, `destroy`, `focus`, `setReadOnly`, `state`, `setValue`, `wrap`,
`link`, `prefixLines`, `insertMention`. Менять их имена и сигнатуры нельзя, не поправив обе стороны.
