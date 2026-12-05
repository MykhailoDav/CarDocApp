# API-контракт backend

Базова адреса: `http://<host>:8000`. Формат: JSON, UTF-8. Кожна відповідь має заголовок
`X-Request-ID`; той самий id є в тілі.

## GET /health

```json
{ "status": "ok", "version": "0.1.0", "ai_configured": true, "model": "gemini-3.8-flash" }
```

`ai_configured: false` означає, що backend запущено без `GEMINI_API_KEY`.

## POST /api/v1/dtc/explain

### Запит

| Поле | Тип | Обов'язкове | Правила |
|---|---|---|---|
| `code` | string | так | до 16 символів; після прибирання пробілів і дефісів — `^[PCBU][0-3][0-9A-F]{3}$`, регістр не важливий |

Коректний: `{"code": "p0401"}` → нормалізується до `P0401`.
Некоректний: `{"code": "HELLO"}` → 422.

### Відповідь 200

| Поле | Тип | Опис |
|---|---|---|
| `request_id` | string | 12 hex-символів |
| `code` | string | нормалізований код |
| `system` | `powertrain` \| `chassis` \| `body` \| `network` | за першою літерою |
| `manufacturer_specific` | bool | друга цифра 1 або 3 |
| `title` | string | до 120 символів |
| `severity` | `low` \| `medium` \| `high` \| `critical` | |
| `drive_advice` | `ok` \| `caution` \| `stop` | |
| `summary` | string | до 1200 символів |
| `possible_causes` | string[] | до 5 |
| `recommended_actions` | string[] | до 5 |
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
