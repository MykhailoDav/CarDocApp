# Технічні рішення

| # | Рішення | Причина | Альтернатива, яку відкинули |
|---|---|---|---|
| ADR-1 | .NET MAUI, тільки Android | Адаптер FNIRSI ELM327 працює через Bluetooth Classic SPP, iOS його не бачить | Kotlin + Android Studio: автор щодня працює з MAUI |
| ADR-2 | `CarDoc.Core` без пакетних залежностей | Ядро використовують застосунок, консольний сканер PID і тести без Android workload | Одна збірка з MAUI |
| ADR-3 | MVVM з CommunityToolkit.Mvvm, partial properties | Генерація INotifyPropertyChanged і команд, compiled bindings | Ручна реалізація INPC |
| ADR-4 | AI на backend, а не в застосунку | Ключ Gemini не можна вбудовувати в APK | Firebase AI Logic на клієнті |
| ADR-5 | FastAPI + Pydantic | Рекомендований стек курсу, Swagger з коробки | Minimal API на ASP.NET Core |
| ADR-6 | Gemini через REST і httpx, без SDK | Одна залежність, повний контроль таймаутів і помилок | `google-genai` SDK |
| ADR-7 | Структурований вивід (`responseJsonSchema`) + повторна перевірка на backend | Схема гарантує форму, але не зміст | Розбір вільного тексту регулярками |
| ADR-8 | Єдиний конверт помилок `{"error": {...}}` з українським `message` | Клієнт показує повідомлення як є, без мапінгу на кожен код | Стандартний формат FastAPI `detail` |
| ADR-9 | Адреса backend у Preferences, редагується на екрані | Адреса залежить від мережі (емулятор чи телефон у Wi-Fi) | Константа в коді, перезбирання під кожну мережу |
| ADR-10 | Навігація через `INavigationService` | ViewModels не тримають посилань на Shell і Page | `Shell.Current.GoToAsync` у ViewModel |
| ADR-11 | Історія пояснень у наявному `cardoc.db3` (sqlite-net), а не в окремій БД чи Room | Застосунок уже має одне SQLite-з'єднання на процес; друге дало б SQLITE_BUSY | Окремий файл, JSON у Preferences |
| ADR-12 | Повна відповідь зберігається як `payload_json` плюс кілька колонок для списку | Екран деталей показує все без нових запитів; список не парсить JSON заради заголовка | Нормалізовані таблиці причин і кроків |
| ADR-13 | Підтвердження видалення — панель на сторінці, а не системний діалог | Той самий підхід, що й скидання кодів на `DtcPage`: ViewModel не залежить від Page | `DisplayAlertAsync` |
| ADR-14 | ЛР5, варіант А: сценарій AI-пояснення в `CarDoc.Core/Explanations` (use case + repository + доменна модель) | Логіку можна тестувати без телефона і backend; Core лишається без пакетів, бо HttpClient і System.Text.Json входять у BCL | Варіант Б (рефакторинг FastAPI); повна Clean Architecture на весь застосунок |
| ADR-15 | Помилки як значення (`ExplanationResult`), а не винятки | Кожна категорія обробляється явно; ViewModel не ловить технічні винятки | Типізовані винятки |
| ADR-16 | Fake-repository з позначкою `IsDemo`, демо-відповіді не зберігаються | Перемикач налагодження не може засмітити історію вигаданими даними | Окрема debug-збірка |

