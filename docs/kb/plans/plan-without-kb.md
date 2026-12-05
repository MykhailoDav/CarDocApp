# План: AI-пояснення коду з урахуванням авто (марка, модель, рік)

## Контекст
Зараз `POST /api/v1/dtc/explain` отримує лише `{"code"}`, і Gemini пояснює код «для будь-якого авто».
Для кодів виробника (P1xxx тощо) це майже марно, а для загальних кодів губляться типові для моделі причини.
Застосунок уже знає авто: `IObdSession.Profile` (`VehicleProfile.Make/Model/ModelYear`) заповнюють
`ObdSession` (марка з WMI під час підключення) і `VehicleIdentityService` (NHTSA/VIN). Треба передати ці
дані на backend і додати їх у prompt. Поле необов'язкове, тож старі версії застосунку працюють як раніше.

Контракт запиту (вкладений об'єкт, бо `model` у відповіді вже означає модель Gemini):
```json
{"code": "P0401", "vehicle": {"make": "Renault", "model": "Espace", "year": 2004}}
```

## Кроки

### Backend
1. `backend/app/schemas.py`: додати `VehicleInfo(BaseModel)` з полями `make`, `model` (обидва
   `str | None`, `max_length` 40/60, валідатор згортає пробіли й переноси рядків через
   `" ".join(v.split())`, а порожній рядок перетворює на `None`) і `year: int | None = Field(None, ge=1980, le=2100)`.
   У `ExplainRequest` додати `vehicle: VehicleInfo | None = None`.
2. `backend/app/explain.py`: `build_user_prompt(code, vehicle=None)`. Якщо є хоча б одне поле, додати рядок
   `Автомобіль: Renault Espace, 2004 р.` і речення: «Врахуй особливості цього авто і типові для нього
   причини; якщо не впевнений, що код для цієї марки означає саме це, скажи про це в summary».
   Для коду виробника з відомою маркою змінити рядок на «Це код виробника {make}…». Без `vehicle` prompt
   лишається байт-у-байт таким самим, як зараз.
3. `backend/app/main.py`:
   - передати `body.vehicle` у `build_user_prompt`;
   - в `on_validation_error` додати одну гілку для `greater_than_equal`, `less_than_equal`,
     `int_parsing` і `int_type`, яка повертає «Некоректний рік випуску.» (зараз туди потрапив би англійський текст Pydantic).

### Застосунок (MAUI)
4. `src/CarDoc.Maui/Services/DtcExplainApiClient.cs`:
   - `record ExplainRequestDto(string Code, VehicleDto? Vehicle)` і `record VehicleDto(string? Make, string? Model, int? Year)`.
     Source-gen `BackendJson` підхопить вкладений тип сам, а snake_case уже налаштований;
   - сигнатура `ExplainAsync(string code, VehicleDto? vehicle, CancellationToken)`. Єдиний виклик зараз в `ExplainViewModel`.
5. `src/CarDoc.Maui/ViewModels/ExplainViewModel.cs`:
   - інжектити `IObdSession` (singleton, вже зареєстрований у `ServiceRegistration`);
   - у конструкторі один раз зняти знімок із `session.Profile`: VM transient, тобто новий при кожному відкритті.
     `VehicleDto` створюється, лише коли є хоча б одне з Make, Model або ModelYear, інакше `null`;
   - `VehicleText` дорівнює «Враховано авто: Renault Espace, 2004» або порожньому рядку, `HasVehicle` дорівнює `VehicleText.Length > 0`;
   - передати знімок у `api.ExplainAsync(code, vehicle, ct)`.
6. `src/CarDoc.Maui/Views/ExplainPage.xaml`: один `Label Style="{StaticResource LabelCaption}"` з
   `Text="{Binding VehicleText}"` і `IsVisible="{Binding HasVehicle}"` у картці введення коду (рядки ~27–45).
   Так користувач бачить, для якого авто прийде пояснення.

### Документація
7. `backend/README.md` і `Readme.uk.md` (розділ «Приклад запиту»): додати другий `curl` з `vehicle` і одне
   речення про те, що поле необов'язкове.

## Тести
- `backend/tests/test_explain.py`:
  - `build_user_prompt("P0401")` без авто не містить «Автомобіль»;
  - з `VehicleInfo(make="Renault", model="Espace", year=2004)` містить усі три значення;
  - make з `"\n"` усередині дає prompt без зайвого переносу рядка;
  - для `P1234` з маркою містить «код виробника Renault».
- `backend/tests/test_api.py`:
  - fake `generate_json` запам'ятовує `user_prompt`, і для POST з `vehicle` перевіряємо, що «Espace» потрапив у prompt;
  - запит без `vehicle` досі дає 200 (вже покрито `test_explain_success`);
  - 422 і український текст для `{"year": 1800}`, `{"year": "abc"}` та `make` довшого за 40 символів (до `test_explain_rejects_bad_input_with_readable_message`).
- C#: проєкту тестів для `CarDoc.Maui` немає, а `CarDoc.Core` не змінюється. Тому для застосунку достатньо збірки і ручної перевірки.

## Перевірка (Definition of Done)
1. `cd backend && pytest`: усе зелене, включно з новими тестами.
2. `dotnet build src/CarDoc.Maui/CarDoc.Maui.csproj -f net*-android` без нових попереджень.
3. Ручна перевірка з запущеним backend:
   - `curl … -d '{"code":"P0401","vehicle":{"make":"Renault","model":"Espace","year":2004}}'` повертає 200, і пояснення згадує авто;
   - `curl … -d '{"code":"P0401"}'` відповідає як раніше;
   - `curl … -d '{"code":"P0401","vehicle":{"year":1800}}'` повертає 422 «Некоректний рік випуску.»
4. Застосунок на реальному авто: підключитися, відкрити «Авто» (заповниться модель і рік), потім «Коди → AI-пояснення».
   На екрані видно «Враховано авто: …», а в лозі backend запит проходить. Без жодного підключеного авто рядка
   немає, і пояснення працює як раніше. Demo-транспорт VIN не віддає, тому там рядка не буде.

## Свідомо не робимо
- Не реалізуємо `IDiagnosticsAdvisor`. Це окремий запланований seam, і цей потік його не використовує.
- Не додаємо ручного вибору або редагування авто на екрані пояснення і не повертаємо авто у відповіді: застосунок і так знає, що надіслав.
