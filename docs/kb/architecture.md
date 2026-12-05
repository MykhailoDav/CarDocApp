# Архітектура

## Компоненти

```mermaid
flowchart TD
    subgraph Android["Android · CarDoc.Maui"]
        V["Views (XAML)<br/>Dashboard · Parameters · Vehicle · Dtc · Explain · History"]
        VM["ViewModels<br/>CommunityToolkit.Mvvm"]
        S["Services<br/>ObdSession · DtcExplainApiClient · BackendSettings · ExplanationHistoryStore"]
    end
    CORE["CarDoc.Core<br/>Elm327Connection · DtcDecoder · PidCatalog · VinDecoder"]
    T{"IObdTransport"}
    BT["ClassicBluetoothTransport"]
    DEMO["DemoTransport"]
    DB[("SQLite cardoc.db3<br/>профілі · сесії · ai_explanations")]
    API["FastAPI backend<br/>backend/app"]
    GEM["Gemini API"]

    V --> VM --> S
    VM --> CORE
    S --> CORE
    CORE --> T --> BT
    T --> DEMO
    S --> DB
    S -- "HTTP JSON" --> API
    API -- "HTTPS, ключ з .env" --> GEM
```

| Компонент | Відповідальність | Технологія |
|---|---|---|
| `CarDoc.Core` | Протокол ELM327, декодування PID/DTC/VIN. Без залежності від MAUI | .NET 10 class library |
| `CarDoc.Maui` | Екрани, ViewModels, Android-транспорт, SQLite, HTTP-клієнт backend | .NET MAUI, Android only |
| `backend/` | Валідація коду, запит до Gemini, перевірка відповіді | Python, FastAPI, httpx |
| Gemini | Генерація пояснення за JSON-схемою | Gemini API (`generateContent`) |

## Потік даних сценарію AI-пояснення

1. `DtcPage`: тап по рядку → `DtcViewModel.ExplainCodeCommand(code)` → `INavigationService`
   → Shell route `explain?code=P0401`.
2. `ExplainViewModel.ApplyQueryAttributes` заповнює поле коду; користувач тисне «Пояснити».
3. `DtcExplainApiClient.ExplainAsync` → `POST {BaseUrl}/api/v1/dtc/explain`
   `{"code":"P0401","vehicle":{...}}`, таймаут 30 с. Авто береться з `IObdSession.Profile`,
   якщо воно відоме і перемикач «Враховувати авто» увімкнений.
4. Backend: `ExplainRequest` (Pydantic) нормалізує код через `app/dtc.py`; некоректний код → 422.
5. `app/explain.py` будує промпт (код, система, авто, позначка «код виробника»), `app/gemini.py` викликає `generateContent` з
   `responseJsonSchema`; таймаут 20 с.
6. `parse_explanation` перевіряє enum-поля і списки; непридатна відповідь → 502.
7. Застосунок десеріалізує JSON (source-generated `BackendJson`) і показує результат або
   повідомлення про помилку з кнопкою «Повторити».
8. Тільки після успішної відповіді `ExplanationHistoryStore.AddAsync` додає рядок у таблицю
   `ai_explanations` того самого файлу `cardoc.db3`. Помилки не зберігаються.

## Локальне сховище (з ЛР4)

Один файл SQLite `cardoc.db3` у приватній теці застосунку, одне з'єднання на процес
(`CarDocDatabase`). Таблиці: `vehicle_profiles`, `vehicle_details`, `sessions`,
`session_samples` (етап 1) і `ai_explanations` (ЛР4).

| Колонка `ai_explanations` | Тип | Призначення |
|---|---|---|
| `id` | INTEGER PK AUTOINCREMENT | локальний ідентифікатор |
| `created_at_ticks` | INTEGER, індекс | час отримання, UTC ticks |
| `code` | TEXT | код, наприклад `P0401` |
| `vehicle_label` | TEXT NULL | авто, якщо його надсилали |
| `severity`, `title` | TEXT | короткий опис для списку |
| `status` | TEXT | завжди `done` |
| `payload_json` | TEXT | повна відповідь backend для екрана деталей |

Записи тільки додаються: повторний запит того самого коду створює новий рядок, старий не змінюється.

## Важливі межі

- `CarDoc.Core` не має жодної пакетної залежності. Не додавати туди MAUI, DI-атрибути чи Preferences.
- Ключ Gemini читається тільки з env backend. Застосунок знає лише адресу backend.
- Усі сервіси, що працюють з адаптером, singleton: ELM327 half-duplex.
