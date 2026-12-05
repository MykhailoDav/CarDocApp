<div align="center">

# CarDoc

**Діагностичний клієнт OBD-II для Android на .NET MAUI**

Читає з автомобіля все, що той готовий віддати — стандартні параметри двигуна,
коди помилок, VIN — і показує це нормальною людською мовою замість шістнадцяткових кодів.

[![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![MAUI](https://img.shields.io/badge/.NET%20MAUI-Android-1A73E8?logo=android&logoColor=white)](https://learn.microsoft.com/dotnet/maui/)
[![ELM327](https://img.shields.io/badge/ELM327-v1.5%20verified-0C8F58)](#перевірене-обладнання)
[![Status](https://img.shields.io/badge/статус-у%20розробці-F5B942)](#дорожня-карта)

[In English](README.md)

</div>

---

## Навіщо це

Коли на панелі загоряється Check Engine, звичайний сканер показує `P0299` — і на цьому
допомога закінчується. Водій або їде на СТО за діагностикою, яку міг би зробити сам,
або гуглить код у телефоні на узбіччі.

CarDoc виходить з іншого припущення: **дані з автомобіля вже доступні, проблема в їхньому
поданні**. Застосунок зчитує все, що віддає ECU, показує параметри в зрозумілому вигляді
і розрізняє, які з них взагалі підтримує конкретне авто — бо Renault 2010 року та
Mitsubishi 2015-го віддають різні набори, і порожня плитка «—» гірша за її відсутність.

---

## Можливості

| | Функція | Статус |
|---|---|---|
| ● | Підключення до ELM327 по Bluetooth Classic (RFCOMM/SPP) | у розробці |
| ● | Автовизначення протоколу шини та збереження профілю авто | у розробці |
| ● | Дашборд живих параметрів: оберти, швидкість, температури, навантаження | у розробці |
| ● | Сканування підтримуваних PID і показ **усіх** доступних параметрів | у розробці |
| ● | Читання VIN, автовизначення марки, моделі, року, двигуна | у розробці |
| ● | Коди помилок: активні, очікувані, постійні | у розробці |
| ○ | Нестандартні параметри виробника (Mode 21/22 за адресою блока) | заплановано |
| ○ | Експорт сесії в CSV | заплановано |
| ● | AI-пояснення кодів помилок через власний backend (FastAPI + Gemini) | готово, ЛР2 |

---

## Архітектура

Сигнал іде знизу вгору: шина автомобіля → адаптер → транспорт → доменна логіка →
ViewModels → екрани. Кожен шар знає про сусіда **лише через інтерфейс**.

```mermaid
flowchart TD
    V["Views · XAML<br/><i>Connection · Dashboard · AllParameters · Vehicle · DTC</i>"]
    VM["ViewModels<br/><i>CommunityToolkit.Mvvm</i>"]
    CORE["CarDoc.Core · доменна логіка<br/><i>Elm327Connection · ObdResponseParser<br/>PidCatalog · DtcDecoder · VinDecoder</i>"]
    T{"IObdTransport"}
    BT["ClassicBluetoothTransport<br/><i>RFCOMM · SPP</i>"]
    DEMO["DemoTransport<br/><i>емулятор, без заліза</i>"]
    ELM["ELM327 адаптер"]
    ECU["ECU автомобіля<br/><i>Mode 01 · 03 · 07 · 09 · 0A</i>"]
    DB[("SQLite<br/>профілі авто · історія")]
    NHTSA["NHTSA vPIC API<br/><i>VIN → марка · модель</i>"]

    V <--> VM
    VM <--> CORE
    CORE <--> T
    CORE <--> DB
    CORE --> NHTSA
    T --> BT
    T --> DEMO
    BT <--> ELM
    ELM <--> ECU
```

Три рішення, на яких тримається решта:

**`CarDoc.Core` не залежить від MAUI.** Це звичайна бібліотека без жодного
`using Microsoft.Maui`. Через це юніт-тести бігають за секунди без Android workload,
а ту саму логіку може використати консольна утиліта або окремий Android Auto head.

**`DemoTransport` — повноцінна реалізація, а не заглушка.** Вона програє записаний лог
реального авто, тож весь інтерфейс перевіряється в емуляторі без адаптера під рукою.
Це ж робить проєкт відтворюваним: репозиторій запускається в будь-кого.

**З'єднанням володіє foreground service, а не сторінка.** Інакше Android обриває опитування
рівно тоді, коли застосунок згортають — тобто в найпотрібніший момент.

---

## Перевірене обладнання

Протокол не вигадувався за документацією — він підтверджений на стенді.

| Параметр | Значення |
|---|---|
| Адаптер | FNIRSI OBD2 |
| З'єднання | Bluetooth Classic SPP (`OBDII`, PIN `1234`) |
| RFCOMM UUID | `00001101-0000-1000-8000-00805F9B34FB` |
| Прошивка | `ELM327 v1.5` |
| Час відгуку | ~56 мс на запит |
| `ATSH` / `ATCRA` | підтримуються — доступна адресація нестандартних блоків |
| Тестове авто | Renault Grand Espace IV 2010, 2.0 dCi |

<details>
<summary><b>Лог підтверджених відповідей</b></summary>

```
ATZ    → ELM327 v1.5
ATSP0  → OK                         лише вмикає автовизначення, пошуку ще НЕ було
ATDPN  → A0                         нічого не визначено — пошук ще не відбувся
0100   → 41 00 98 3B 80 11          PID 01,04,05,0B,0C,0D,0F,10,11,1C,1F
ATDPN  → A8                         ISO 15765-4, CAN 11 bit, 250 kbps
0120   → 41 20 A0 01 80 00          PID 21,23,30,31 — наступних діапазонів немає
0105   → 41 05 6A                   0x6A = 106 → 106-40 = 66 °C
```

Ці відповіді використані як фікстури в юніт-тестах: якщо зламається робота з реальним
авто, тести впадуть на конкретних байтах, а не абстрактних прикладах.

**Найдорожча грабля:** `ATSP0` лише *вмикає* автовизначення — сам пошук протоколу
відбувається на **першому OBD-запиті**. Тому `ATDPN`, заданий до `0100`, відповідає `A0`
(«автоматично, ще нічого не визначено»), а не `A8`, і знайдений протокол не зберігається
взагалі. При автовизначенні `ATDPN` має йти **після** `0100`; при форсованому `ATSPn` —
може йти раніше, бо цифрі не потрібен пошук.

**Ще одна грабля, варта згадки:** форсований `ATSP6` (CAN 500 kbps) давав `NO DATA` —
у цього авто шина працює на 250 kbps, тобто протокол 8. Протокол є властивістю
автомобіля, а не константою застосунку, тому він визначається один раз і зберігається
у профіль.

</details>

---

## Стек

| Шар | Технології |
|---|---|
| UI | .NET MAUI, XAML, `GraphicsView` для приладів |
| Патерн | MVVM, `CommunityToolkit.Mvvm` |
| DI | `Microsoft.Extensions.DependencyInjection` |
| Зв'язок | Android `BluetoothSocket`, RFCOMM |
| Сховище | SQLite |
| Тести | xUnit, FluentAssertions |

---

## Структура репозиторію

```
backend/                  FastAPI-сервіс AI-пояснень кодів помилок (Gemini)
src/
├── CarDoc.Core/          доменна логіка, без MAUI — парсери, PID, DTC, VIN
└── CarDoc.Maui/           MAUI-застосунок, тільки Android
tools/
└── CarDoc.PidScanner/    консольний сканер нестандартних PID
tests/
└── CarDoc.Core.Tests/    юніт-тести доменної логіки
```

---

## Запуск

```bash
git clone https://github.com/<user>/cardoc-obd-maui.git
cd cardoc-obd-maui

dotnet restore
dotnet test                                    # тести ядра, без Android workload
dotnet build src/CarDoc.Maui -f net11.0-android
```

**В емуляторі.** Запустіть застосунок, на екрані підключення оберіть режим **Демо** —
всі екрани працюватимуть на записаному лозі реального авто.

**На реальному авто.** Увімкніть запалювання, спаруйте адаптер у налаштуваннях Android
(PIN `1234`), у застосунку оберіть пристрій `OBDII` і натисніть «Підключитись». Перше
підключення до нового авто займає кілька секунд на автовизначення протоколу, наступні —
миттєві.

Потрібен Android SDK та MAUI workload: `dotnet workload install maui-android`.

---

## AI-пояснення кодів помилок

Користувач торкається коду на вкладці «Помилки» (або вводить його вручну), застосунок
надсилає код на backend, backend просить Gemini пояснити його і повертає структуровану
відповідь: назву, критичність, чи можна їхати, причини і кроки. API-ключ живе тільки
в `backend/.env` на ноутбуці, у застосунок і в Git він не потрапляє.

```
Android (MAUI) ──HTTP JSON──▶ FastAPI backend ──HTTPS──▶ Gemini API
   ExplainPage    POST /api/v1/dtc/explain      generateContent (JSON schema)
```

**1. Backend** (докладно — [backend/README.md](backend/README.md)):

```bash
cd backend
python3 -m venv .venv && source .venv/bin/activate
pip install -r requirements-dev.txt
cp .env.example .env            # вписати GEMINI_API_KEY
uvicorn app.main:app --host 0.0.0.0 --port 8000 --env-file .env
```

**2. Застосунок.** Зберіть і запустіть як звичайно. На екрані «AI-пояснення» у полі
«Сервер CarDoc AI» вкажіть адресу backend:

| Де запущено застосунок | Адреса |
|---|---|
| Android-емулятор | `http://10.0.2.2:8000` (за замовчуванням) |
| Телефон у тій самій Wi-Fi, що й ноутбук | `http://<IP ноутбука>:8000`, IP: `ipconfig getifaddr en0` |

**Приклад запиту і відповіді:**

```bash
curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' -d '{"code":"P0401"}'
```

```json
{
  "request_id": "3f9c1a7b2e10",
  "code": "P0401",
  "system": "powertrain",
  "manufacturer_specific": false,
  "title": "Недостатня витрата в системі EGR",
  "severity": "medium",
  "drive_advice": "caution",
  "summary": "…",
  "possible_causes": ["…"],
  "recommended_actions": ["…"],
  "model": "gemini-3.5-flash-lite",
  "latency_ms": 2140,
  "disclaimer": "Пояснення згенероване AI і є довідковим…"
}
```

Кожне успішне пояснення зберігається в локальну історію (SQLite, таблиця `ai_explanations`):
кнопка «Історія пояснень» на екрані AI-пояснення, деталі запису, видалення з підтвердженням.
Помилки в історію не потрапляють.

**Архітектура мобільного сценарію (ЛР5, варіант А — Mobile Architecture).** Сценарій
«код → пояснення» винесено в `CarDoc.Core/Explanations`: `ExplainViewModel` → `ExplainDtcUseCase`
→ `IDtcExplanationRepository` (`RemoteDtcExplanationRepository` або `FakeDtcExplanationRepository`)
і `IExplanationHistory`. Контрольне розширення: перемикач «Демо-відповіді без сервера» на екрані
AI-пояснення. Тести: `dotnet test tests/CarDoc.Core.Tests --filter Explanations`.
Деталі: [docs/kb/architecture.md](docs/kb/architecture.md).

**Розвиток AI (ЛР6, варіант А).** Пояснення спирається на довідник кодів CarDoc
(`src/CarDoc.Core/Resources/dtc-codes.json`, 708 кодів) і на поточні показники двигуна, якщо
авто підключене. Для кодів, значення яких невідоме (код виробника без марки), застосунок
показує окрему картку «Немає надійного пояснення» замість вигадки. Оцінювання:
`python backend/eval/run_eval.py`, див. [docs/kb/ai-component.md](docs/kb/ai-component.md).

Помилки приходять в одному форматі: `{"error": {"code": "invalid_input", "message": "…", "request_id": "…"}}`
з кодами 422 (некоректний код), 502 (AI повернув непридатну відповідь), 503 (AI недоступний
або не налаштований), 504 (AI не відповів вчасно).

---

## Збірка APK і перевірка (ЛР7)

**Вимоги до середовища:** .NET SDK 11, `dotnet workload install maui-android`, Android SDK
(API 35), JDK 17; Python 3.11+ для backend; ключ Gemini з
[Google AI Studio](https://aistudio.google.com/apikey).

```bash
# 1. Тести
dotnet test tests/CarDoc.Core.Tests
cd backend && pytest -q && cd ..

# 2. Самодостатній APK (Release, підписаний debug-ключем)
dotnet publish src/CarDoc.Maui -f net11.0-android -c Release
#    → src/CarDoc.Maui/bin/Release/net11.0-android/publish/com.cardoc.diagnostics-Signed.apk

# 3. Встановлення на емулятор або телефон з увімкненою USB-налагодженням
adb install -r src/CarDoc.Maui/bin/Release/net11.0-android/publish/com.cardoc.diagnostics-Signed.apk

# 4. Backend на ноутбуці
cd backend && source .venv/bin/activate
uvicorn app.main:app --host 0.0.0.0 --port 8000 --env-file .env
```

APK з `dotnet build -c Debug` для такого встановлення не годиться: debug-збірка розрахована на fast
deployment, .NET-збірок у самому APK немає, і на чистому емуляторі застосунок падає на старті
(`Failed to load System.Private.CoreLib.dll`). Для запуску з IDE це не заважає.

**Адреса backend у застосунку:** вкладка «Помилки» → «AI-пояснення коду вручну» → поле «Сервер
CarDoc AI». Емулятор — `http://10.0.2.2:8000`. Телефон — `http://<IP ноутбука>:8000`, IP
на macOS: `ipconfig getifaddr en0`. Якщо телефон не бачить сервер, дозвольте вхідні з'єднання
для Python у брандмауері macOS.

**Швидка перевірка:** `curl http://<адреса>:8000/health` має показати `"ai_configured": true`
і `"catalog_entries": 708`. Далі в застосунку: Підключення → Демо → «Помилки» → торкнутися
P0401 → пояснення з рядком «Звірено з довідником CarDoc».

Фінальна версія позначається тегом `lab7-final`: `git tag lab7-final && git push origin lab7-final`.

---

## Дорожня карта

**Етап 1 — збір даних** *(поточний)*
Транспорт, декодування стандартних режимів, ідентифікація авто, повний набір екранів.
Без жодного AI: спершу треба навчитися надійно читати.

**Етап 2 — інтелектуальний шар**
Backend на FastAPI, пояснення кодів помилок природною мовою з оцінкою критичності,
розпізнавання VIN з фото через ML Kit.

**Етап 3 — за межами курсу**
Нестандартні параметри трансмісії, вивід на Android Auto, довгі сесії логування.

---

## Академічний контекст

Проєкт виконується в межах курсу **«Програмування мобільних додатків»**,
Національний університет «Львівська політехніка», кафедра ІКТ, група ІК-31.
Обрана галузь — автомобільна.

---

## Застереження

Застосунок надає інформацію з бортової діагностики і **не є заміною професійної
діагностики**. Скидання кодів помилок стирає дані готовності систем і не усуває причину
несправності. Не взаємодійте з застосунком під час руху.

## Ліцензія

MIT
