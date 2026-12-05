# Архітектура

## Компоненти

```mermaid
flowchart TD
    subgraph Android["Android · CarDoc.Maui"]
        V["Views (XAML)<br/>Dashboard · Parameters · Vehicle · Dtc · Explain · History"]
        VM["ViewModels<br/>CommunityToolkit.Mvvm"]
        S["Services<br/>ObdSession · BackendSettings · SqliteExplanationHistory"]
    end
    CORE["CarDoc.Core<br/>Elm327Connection · DtcDecoder · VinDecoder<br/>ExplainDtcUseCase · RemoteDtcExplanationRepository"]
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
    CORE -- "HTTP JSON" --> API
    API -- "HTTPS, ключ з .env" --> GEM
```

| Компонент | Відповідальність | Технологія |
|---|---|---|
| `CarDoc.Core` | Протокол ELM327, декодування PID/DTC/VIN. Без залежності від MAUI | .NET 10 class library |
| `CarDoc.Core/Explanations` | Сценарій AI-пояснення: use case, доменна модель, HTTP-repository, fake (з ЛР5) | .NET 10, без пакетів |
| `CarDoc.Maui` | Екрани, ViewModels, Android-транспорт, SQLite | .NET MAUI, Android only |
| `backend/` | Валідація коду, запит до Gemini, перевірка відповіді | Python, FastAPI, httpx |
| Gemini | Генерація пояснення за JSON-схемою | Gemini API (`generateContent`) |

## Шари сценарію AI-пояснення в застосунку (після ЛР5, варіант А)

```
ExplainPage (XAML)
   │ дія користувача
ExplainViewModel ── ExplainUiState: Idle · Loading · Success · Error
   │
ExplainDtcUseCase            CarDoc.Core/Explanations   валідація коду, правило «що зберігати»
   │                    ╲
IDtcExplanationRepository  IExplanationHistory          інтерфейси в Core, без MAUI
   │                          │
SwitchableDtcExplanationRepository   SqliteExplanationHistory (CarDoc.Maui)
   ├── RemoteDtcExplanationRepository  HTTP + JSON + мапінг помилок (Core/Explanations/Remote)
   └── FakeDtcExplanationRepository    заготовлені відповіді, режим налагодження і тести
```

| Шар | Клас | Знає про | Не знає про |
|---|---|---|---|
| UI | `ExplainPage`, `ExplainViewModel` | стани екрана, `DtcExplanation`, `ExplanationFailure` | HTTP, JSON, SQLite, коди статусів |
| Прикладна логіка | `ExplainDtcUseCase` | правила коду, інтерфейси repository і history | джерело даних, платформу |
| Доменна модель | `DtcExplanation`, `ExplanationResult`, `ExplanationErrorKind` | нічого зовнішнього | — |
| Дані | `RemoteDtcExplanationRepository` + `ExplanationMapper` + internal DTO | формат API, статуси HTTP | UI |
| Платформа | `SqliteExplanationHistory`, `BackendSettings` (`IBackendEndpoint`) | SQLite, Preferences | правила сценарію |

Залежності передаються через конструктор, граф будує `ServiceRegistration`. Перемикач
«Демо-відповіді без сервера» (контрольне розширення ЛР5) обирає реалізацію repository на
кожен запит.

### Проблеми початкової реалізації (ЛР2–ЛР4), які усунув рефакторинг

| # | Проблема | Де була | Як усунуто |
|---|---|---|---|
| P1 | ViewModel сама викликала HTTP-клієнт і знала про `BackendException` | `ExplainViewModel` → `DtcExplainApiClient` | ViewModel залежить тільки від `ExplainDtcUseCase` |
| P2 | Транспортний DTO (`DtcExplanationDto`, рядки `"medium"`) був моделлю екрана і моделлю сховища | `ExplainPage.xaml`, `ExplanationHistoryStore` | доменна `DtcExplanation` з enum; DTO internal в `Remote/` |
| P3 | Помилки — довільні рядки з `catch`, без категорій; повтор неможливо було відрізнити від виправлення вводу | `DtcExplainApiClient` | `ExplanationErrorKind` + `CanRetry`; окрема команда `RetryCommand` |
| P4 | ViewModel мала три відповідальності: запит, збереження в історію, стани | `ExplainViewModel` (ЛР4) | збереження — у use case, стани — `ExplainUiState` |
| P5 | Логіку сценарію неможливо було протестувати без телефона і backend | `CarDoc.Maui` | use case і repository в `CarDoc.Core`, 30+ тестів з fake |

## Потік даних сценарію AI-пояснення

1. `DtcPage`: тап по рядку → `DtcViewModel.ExplainCodeCommand(code)` → `INavigationService`
   → Shell route `explain?code=P0401`.
2. `ExplainViewModel.ApplyQueryAttributes` заповнює поле коду; користувач тисне «Пояснити».
3. `ExplainDtcUseCase` нормалізує код (некоректний — `InvalidInput` без мережі) і викликає
   `IDtcExplanationRepository`. `RemoteDtcExplanationRepository` → `POST {BaseUri}/api/v1/dtc/explain`
   `{"code":"P0401","vehicle":{...}}`, таймаут 30 с. Авто береться з `IObdSession.Profile`,
   якщо воно відоме і перемикач «Враховувати авто» увімкнений.
4. Backend: `ExplainRequest` (Pydantic) нормалізує код через `app/dtc.py`; некоректний код → 422.
5. `app/explain.py` будує промпт (код, система, авто, позначка «код виробника»), `app/gemini.py` викликає `generateContent` з
   `responseJsonSchema`; таймаут 20 с.
6. `parse_explanation` перевіряє enum-поля і списки; непридатна відповідь → 502.
7. `ExplanationMapper` перетворює JSON на `DtcExplanation`; невідомі enum-значення або
   відсутній текст → `InvalidResponse`. Статуси 422/502/503/504 → відповідні категорії.
8. Тільки успішна і не демо-відповідь потрапляє в `IExplanationHistory.AddAsync`
   (таблиця `ai_explanations` файлу `cardoc.db3`). Збій запису не перетворює відповідь на помилку.
9. `ExplainViewModel` переводить результат у `Success` або `Error` (з «Повторити», якщо `CanRetry`).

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
