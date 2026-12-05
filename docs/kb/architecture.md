# Архітектура

## Компоненти

```mermaid
flowchart TD
    subgraph Android["Android · CarDoc.Maui"]
        V["Views (XAML)<br/>Dashboard · Parameters · Vehicle · Dtc · Explain"]
        VM["ViewModels<br/>CommunityToolkit.Mvvm"]
        S["Services<br/>ObdSession · DtcExplainApiClient · BackendSettings"]
    end
    CORE["CarDoc.Core<br/>Elm327Connection · DtcDecoder · PidCatalog · VinDecoder"]
    T{"IObdTransport"}
    BT["ClassicBluetoothTransport"]
    DEMO["DemoTransport"]
    DB[("SQLite<br/>профілі · сесії")]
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

## Важливі межі

- `CarDoc.Core` не має жодної пакетної залежності. Не додавати туди MAUI, DI-атрибути чи Preferences.
- Ключ Gemini читається тільки з env backend. Застосунок знає лише адресу backend.
- Усі сервіси, що працюють з адаптером, singleton: ELM327 half-duplex.
