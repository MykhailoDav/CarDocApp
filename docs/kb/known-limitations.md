# Відомі обмеження, борг і ризики

## Обмеження

| # | Обмеження | Наслідок |
|---|---|---|
| L1 | Backend запускається локально на ноутбуці | Телефон має бути в тій самій Wi-Fi; адресу треба ввести вручну |
| L2 | HTTP без TLS між телефоном і backend (`cleartextTrafficPermitted`) | Прийнятно для локальної мережі; хостинг вимагає HTTPS і вимкнення cleartext |
| L3 | Gemini free tier: квоти і мережа | При вичерпанні квоти запит отримує 503 |
| L4 | Коди виробника (P1xxx) | AI-пояснення менш надійне, екран попереджає про це |
| L5 | Застосунок тільки під Android | Адаптер працює через Bluetooth Classic SPP, iOS його не підтримує |

## Технічний борг

| # | Борг | Де |
|---|---|---|
| D1 | `ExplainViewModel` напряму викликає `DtcExplainApiClient` і показує транспортний DTO | `ViewModels/ExplainViewModel.cs` |
| D2 | Помилки клієнта — довільні рядки в `BackendException`, без категорій | `Services/DtcExplainApiClient.cs` |
| D3 | HTTP-клієнт живе в MAUI-проєкті, тому його не покривають юніт-тести ядра | `CarDoc.Maui/Services` |
| D4 | Backend створює `httpx.AsyncClient` на кожен запит | `backend/app/gemini.py` |

## Ризики

- Модель може змінити поведінку з новою версією: модель задається через `GEMINI_MODEL`,
  відповідь завжди перевіряється `parse_explanation`.
- Якщо Google змінить формат `generateContent`, backend поверне 502, а не впаде.
