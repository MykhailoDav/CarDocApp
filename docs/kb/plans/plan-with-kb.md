# План: марка, модель і рік авто в AI-поясненні коду

## Контекст

Зараз `POST /api/v1/dtc/explain` приймає тільки `code`, і `build_user_prompt` (`backend/app/explain.py:48`)
будує промпт лише з коду і системи. Gemini не знає, яке це авто, тому для кодів виробника (P1xxx)
і для типових слабких місць моделі пояснення загальне. Застосунок марку, модель і рік уже знає
(`VehicleProfile.Make/Model/ModelYear`, SQLite), але бекенду їх не передає.

Мета: застосунок надсилає дані авто, якщо вони відомі, а бекенд додає їх у промпт. Без авто все
працює як зараз: поля необов'язкові, старий запит `{"code":"P0401"}` залишається валідним.

Зміна зачіпає два компоненти (backend і app), тому за `ai-instructions.md` п.2 потрібне підтвердження плану.

## Контракт (зміна з поясненням)

У запит додаються три необов'язкові поля. Імена пласкі й з префіксом, щоб не плутати `model`
авто з полем `model` (модель Gemini) у відповіді. Окремий вкладений тип для них не потрібен.

| Поле | Тип | Правила |
|---|---|---|
| `vehicle_make` | string \| null | до 64 символів; пробіли згортаються; порожній рядок вважається відсутнім |
| `vehicle_model` | string \| null | те саме |
| `vehicle_year` | int \| null | 1980–2100 |

Відповідь не змінюється.

## Кроки

### 1. Backend: схема — `backend/app/schemas.py`
- `ExplainRequest`: три поля `str | None = Field(None, max_length=64)` / `int | None = Field(None, ge=1980, le=2100)`.
- Один `field_validator("vehicle_make", "vehicle_model")`: `" ".join(v.split()) or None`.
  Він прибирає переноси рядків, через які можна підкласти власні інструкції в промпт, і перетворює `""` на `None`.

### 2. Backend: промпт — `backend/app/explain.py`
- `build_user_prompt(code, make=None, model=None, year=None)`. Значення за замовчуванням зберігають
  наявні виклики й тести. Модуль і далі не залежить від FastAPI, бо отримує прості значення, а не `ExplainRequest`.
- Якщо відоме хоч одне значення, у промпт додаються два рядки:
  - `Автомобіль: Renault Espace 2015 (з VIN, може бути неточно).`
  - `Якщо знаєш типові причини цього коду саме для цього авто, назви їх першими; якщо ні — пиши загально і не вигадуй.`

### 3. Backend: endpoint — `backend/app/main.py`
- Рядок 103: `build_user_prompt(body.code, body.vehicle_make, body.vehicle_model, body.vehicle_year)`.
- `on_validation_error` (рядки 66–73): додати гілку для `greater_than_equal`, `less_than_equal`,
  `int_parsing` і `int_type` з текстом `"Некоректний рік випуску."`. Без неї користувач побачить
  англійський текст Pydantic, а це порушує правило 8.

### 4. App: DTO і клієнт — `src/CarDoc.Maui/Services/DtcExplainApiClient.cs`
- `ExplainRequestDto(string Code, string? VehicleMake, string? VehicleModel, int? VehicleYear)`.
  Наявна політика `SnakeCaseLower` сама дасть `vehicle_make` тощо, тож `BackendJson` міняти не треба.
- `ExplainAsync(string code, VehicleProfile? vehicle, CancellationToken)` →
  `new ExplainRequestDto(code.Trim(), vehicle?.Make, vehicle?.Model, vehicle?.ModelYear)`.
  Метод викликається тільки в `ExplainViewModel.cs:119`.

### 5. App: звідки брати авто — `src/CarDoc.Maui/ViewModels/ExplainViewModel.cs`
- У конструктор додати `IObdSession session` та `IVehicleProfileStore profileStore`. Обидва вже
  зареєстровані як singleton, а `ExplainViewModel` створює DI (`ViewRegistration.cs:54`), тож
  реєстрацію змінювати не треба.
- Перед запитом: `var vehicle = await TryGetVehicleAsync(ct);` → `api.ExplainAsync(code, vehicle, ct)`.
- `TryGetVehicleAsync` (≈10 рядків):
  - повертає `null`, якщо `session.State != ObdSessionState.Connected`. Під час handshake
    `session.Profile` — це лише здогад, останнє використане авто (`ObdSession.cs:730`); після
    відключення він `null`;
  - інакше повертає `await profileStore.GetAsync(session.Profile.Vin, ct) ?? session.Profile`;
  - у `try/catch` будь-яка помилка, крім скасування, повертає `session.Profile`: зламане сховище
    не повинно ламати пояснення.
- Свіжий рядок зі сховища потрібен, бо `session.Profile` після підключення містить лише марку
  з WMI (`ObdSession.cs:833`). Модель і рік записує в SQLite екран «Авто»
  (`VehicleIdentityService.ResolveProfileAsync`) в окремий об'єкт, і сесія його не бачить.

### 6. Тести — `backend/tests/`
- `test_explain.py`:
  - промпт з `("P0401", "Renault", "Espace", 2015)` містить `Renault Espace 2015`;
  - промпт без авто не містить `Автомобіль`, тобто поведінка не змінилась.
- `test_api.py`:
  - запит з трьома полями дає 200, а фейковий `generate_json` отримує `user_prompt` з маркою (захопити аргумент);
  - `vehicle_make: "  "` вважається відсутнім (у промпті немає `Автомобіль`);
  - `vehicle_year: 1700` і `vehicle_make` довжиною 65 символів дають 422 `invalid_input` з українським повідомленням;
  - наявний `test_explain_success` (`{"code":"p0401"}`) показує, що запити без авто й далі працюють.
- C#: у MAUI-проєкту немає тестів (борг D3), тому для app-частини перевіркою слугують збірка й ручний сценарій.

### 7. Knowledge Base — `docs/kb/`
- `api-contract.md`: три рядки в таблицю запиту і приклад з авто.
- `ai-component.md`, розділ «Вхід і вихід»: промпт містить авто, якщо його передано.
- `testing.md`: `curl` з авто і ручний сценарій M8 (нижче).
- `architecture.md`, потік даних, крок 3: тіло запиту `{"code", "vehicle_*"}`.

## Перевірка, що готово

1. `cd backend && pytest -q`: усі тести зелені, нові теж.
2. `dotnet build src/CarDoc.Maui/CarDoc.Maui.csproj -f net10.0-android` без помилок
   (`.editorconfig` ламає збірку при порушеннях стилю).
3. `dotnet test tests/CarDoc.Core.Tests` залишається зеленим (Core не змінюється).
4. Вручну, backend:
   ```bash
   curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' \
     -d '{"code":"P0401","vehicle_make":"Renault","vehicle_model":"Espace","vehicle_year":2015}'
   curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' -d '{"code":"P0401"}'
   curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' -d '{"code":"P0401","vehicle_year":1700}'
   ```
   Очікування: 200 з поясненням, де згадано авто; 200 як раніше; 422 «Некоректний рік випуску.».
5. Вручну, застосунок (M8). Режим Демо: «Підключити», екран «Авто» (заповнює модель і рік),
   «Помилки», тап по P0401. Пояснення згадує авто; на backend тимчасово залоговано `user_prompt` або
   видно відповідь. Те саме без підключення: пояснення працює, авто не передається.
6. Регресія п.10: «код → AI-пояснення» вручну, без авто (M1–M7 з `testing.md`).

## Що свідомо не робимо
- Не показуємо на екрані «Пояснення для: …» і не даємо вводити авто вручну.
- Не передаємо VIN і двигун.
- Не повертаємо авто у відповіді.
