# API-контракт backend

Базова адреса: `http://<host>:8000`. Формат: JSON, UTF-8. Кожна відповідь має заголовок
`X-Request-ID`; той самий id є в тілі.

## GET /health

```json
{ "status": "ok", "version": "0.2.0", "ai_configured": true, "model": "gemini-3.5-flash-lite", "catalog_entries": 708 }
```

`ai_configured: false` означає, що backend запущено без `GEMINI_API_KEY`.

## POST /api/v1/dtc/explain

### Запит

| Поле | Тип | Обов'язкове | Правила |
|---|---|---|---|
| `code` | string | так | до 16 символів; після прибирання пробілів і дефісів — `^[PCBU][0-3][0-9A-F]{3}$`, регістр не важливий |
| `vehicle` | object \| null | ні | авто, з якого зчитано код (з ЛР3) |
| `vehicle.make` | string \| null | ні | до 40 символів |
| `vehicle.model` | string \| null | ні | до 60 символів |
| `vehicle.year` | int \| null | ні | 1980–2035 |

Коректний: `{"code": "p0401", "vehicle": {"make": "Renault", "model": "Grand Espace", "year": 2010}}`.
Некоректні: `{"code": "HELLO"}` → 422, `{"code": "P0401", "vehicle": {"year": 1800}}` → 422.

| `readings` | array \| null | ні | до 12 поточних показників (з ЛР6) |
| `readings[].name` | string | так | 1–80 символів (до ЛР7 було 40, див. known-limitations) |
| `readings[].value` | number | так | скінченне число (NaN, Infinity → 422) |
| `readings[].unit` | string | ні | до 12 символів |
| `use_catalog` | bool | ні | за замовчуванням `true`; `false` — поведінка ЛР2–3 без довідника, тільки для оцінювання |

Поле `vehicle` додано в ЛР3, `readings` і `use_catalog` — у ЛР6, усі зворотно сумісно: запит
`{"code": "P0401"}` працює як у ЛР2.
Перед вставкою в промпт значення очищуються від керуючих символів і переносів рядка.

### Відповідь 200

| Поле | Тип | Опис |
|---|---|---|
| `request_id` | string | 12 hex-символів |
| `code` | string | нормалізований код |
| `system` | `powertrain` \| `chassis` \| `body` \| `network` | за першою літерою |
| `manufacturer_specific` | bool | друга цифра 1 або 3 |
| `status` | `ok` \| `insufficient_data` | з ЛР6: чи відоме значення коду |
| `title` | string | до 120 символів |
| `vehicle_label` | string \| null | «Renault Grand Espace 2010», якщо в запиті було авто |
| `severity` | `low` \| `medium` \| `high` \| `critical` | |
| `drive_advice` | `ok` \| `caution` \| `stop` | |
| `summary` | string | до 1200 символів |
| `possible_causes` | string[] | до 5 |
| `recommended_actions` | string[] | до 5 |
| `grounding.catalog_match` | bool | з ЛР6: код знайдено в довіднику CarDoc |
| `grounding.catalog_title` | string \| null | опис з довідника |
| `grounding.readings_used` | int | скільки показників передано моделі |
| `model` | string | модель Gemini |
| `latency_ms` | int | час обробки на backend |
| `disclaimer` | string | фіксоване застереження |

### Помилки

Тіло завжди: `{"error": {"code": "...", "message": "...", "request_id": "..."}}`.
`message` українською і безпечний для показу користувачу.

| HTTP | `error.code` | Коли |
|---|---|---|
| 422 | `invalid_input` | порожній, відсутній або некоректний код, невалідний JSON |
| 502 | `ai_bad_response` | Gemini відповів, але не за схемою або порожньо |
| 503 | `ai_not_configured` | немає `GEMINI_API_KEY` |
| 503 | `ai_unavailable` | мережа, квота, HTTP-помилка Gemini |
| 504 | `ai_timeout` | Gemini не відповів за `GEMINI_TIMEOUT_S` |
| 500 | `internal_error` | непередбачена помилка; деталі тільки в лозі |
