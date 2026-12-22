# HisobNavo

Учётная платформа для небольших магазинов Таджикистана: долги покупателей (насия), касса и POS, склад, поставщики, отчёты, Telegram-уведомления, офлайн-PWA и AI-ассистент только для чтения. Реализованы этапы V1–V6 из технического задания, плюс сценарии «Тетради продавца».

## Стек

| Слой | Технологии |
|---|---|
| Backend | ASP.NET Core 10 (Minimal API), EF Core 10, PostgreSQL 17 (Npgsql) |
| Frontend | Blazor WebAssembly PWA (хостится тем же API), офлайн-очередь и кэш в localStorage |
| Интеграции | Telegram Bot API (polling / webhook), импорт и экспорт Excel (ClosedXML) |
| Тесты | xUnit, WebApplicationFactory, Testcontainers PostgreSQL |

## Архитектура (Clean Architecture)

```
src/
  HisobNavo.Domain          сущности и инварианты (без зависимостей): Ledger, Sales, Inventory, Shops, Identity, Platform, Notifications
  HisobNavo.Contracts       DTO API (общие для Api и Web, без зависимостей)
  HisobNavo.Application     сценарии (сервисы), права, аудит, outbox, идемпотентность, отчёты, синхронизация, ассистент
  HisobNavo.Infrastructure  EF Core (AppDbContext, миграции), фоновые задачи, Telegram, Excel
  HisobNavo.Api             хостинг: JWT, rate limiting, ProblemDetails, endpoints /api/v1, раздача PWA
  HisobNavo.Web             Blazor WASM PWA: страницы, локализация tg/ru/en/uz, офлайн-синхронизация
tests/
  HisobNavo.Domain.Tests            доменные правила, а также полнота локализации UI и бота
  HisobNavo.Architecture.Tests      направление зависимостей между слоями, decimal для денег, доменные типы не утекают в Contracts
  HisobNavo.Api.IntegrationTests    реальный API + PostgreSQL в контейнере
  HisobNavo.E2E                     сценарии Playwright в браузере против запущенного приложения
```

Зависимости направлены только внутрь: `Api → Infrastructure → Application → Domain/Contracts`. Это проверяют архитектурные тесты. Решения описаны в [docs/adr](docs/adr).

## Ключевые бизнес-правила

- **Деньги** — `decimal` / `numeric(14,2)`, сумма в диапазоне 0 < x ≤ 1 000 000, округление `MidpointRounding.AwayFromZero`.
- **Журнал операций неизменяем.** Исправление делается только сторнированием (Reversal). Продавец может отменить свою операцию в течение 24 ч, владелец — любую. Повторное сторно запрещено уникальным индексом.
- **Удержания** (комиссия банка или кошелька) — операция хранит `gross`, `deduction`, `net`, ставку и вид удержания. Долг закрывается на `gross`, на счёт поступает `net`. Ставки версионируются по дате начала действия.
- **Лимит долга и переплата** требуют явного подтверждения: API отвечает `422` (`NeedsConfirmation`), действие пишется в аудит. Переплата превращается в аванс (отрицательный баланс).
- **Конкурентность** — `xmin` (row version) у покупателей, поставщиков и остатков.
- **Идемпотентность** — каждый создающий POST требует заголовок `Idempotency-Key`. Повтор с тем же ключом возвращает `200` с тем же ресурсом, первый вызов — `201`.
- **Мультиарендность** — глобальный query filter по `shop_id`. Чужие данные отдают `404`.
- **Время** хранится в UTC, отчётные дни считаются в `Asia/Dushanbe`.
- **Безопасность:**
  - Access-токен JWT живёт 15 мин, refresh-токен — 30 дней, refresh ротируется.
  - Вход блокируется после 5 неудачных попыток.
  - На маршруты auth, sync и assistant наложен rate limit.
  - `audit_log` только пополняется.
- **Outbox и Telegram:**
  - Отправка делается до 5 попыток, затем сообщение уходит в dead-letter.
  - Инвайт хранится как хеш и живёт 24 ч.
  - Напоминание о долге — не чаще 1 раза в 24 ч.
- **Тарифы** — Free, Pro (99 сомони) и Business (249 сомони) с лимитами и флагами функций. Просроченная подписка работает как Free.

## Запуск локально

Требования: .NET SDK 10, Docker (для PostgreSQL и интеграционных тестов).

```bash
# 1. PostgreSQL
docker run -d --name hisobnavo-db -e POSTGRES_PASSWORD=<pwd> -e POSTGRES_DB=hisobnavo -p 5432:5432 postgres:17-alpine

# 2. Секреты (только user-secrets, не appsettings)
cd src/HisobNavo.Api
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Database=hisobnavo;Username=postgres;Password=<pwd>"
dotnet user-secrets set "Jwt:SigningKey" "<не менее 32 байт случайных данных>"
dotnet user-secrets set "Telegram:BotToken" "<token>"   # необязательно

# 3. Запуск (в Development миграции применяются автоматически)
dotnet run --project src/HisobNavo.Api
```

PWA открывается по адресу API (`/`), OpenAPI — по `/openapi/v1.json` (только в Development). Проверки здоровья: `/health/live`, `/health/ready`.

### Миграции

```bash
dotnet ef migrations add <Name> -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api -o Persistence/Migrations
dotnet ef migrations has-pending-model-changes -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api
```

Если глобальный `dotnet-ef` собран под старую версию runtime, задайте `DOTNET_ROLL_FORWARD=LatestMajor`.

## Тесты

```bash
dotnet test tests/HisobNavo.Domain.Tests
dotnet test tests/HisobNavo.Architecture.Tests
dotnet test tests/HisobNavo.Api.IntegrationTests   # нужен Docker
```

Тест локализации проверяет:

- у каждого ключа `T("...")` в `.razor` и `.cs` есть перевод на 4 языка;
- у каждого значения enum, которое показывается в UI, есть перевод;
- наборы ключей текстов бота одинаковы во всех языках.

### Сценарии в браузере (Playwright)

`tests/HisobNavo.E2E` проверяет запущенный экземпляр приложения в Chromium при ширине экрана 360 px:

- `smoke.js` — переход на страницу входа, регистрация, создание покупателя и обход всех разделов. Проверяет, что нет ошибки Blazor и горизонтальной прокрутки;
- `flow.js` — переключение на русский, выдача и погашение долга картой, создание товара, открытие смены, продажа на кассе с подтверждением при нехватке остатка, проверка списка продаж.

Каждый прогон регистрирует новый магазин, поэтому запускайте сценарии только на тестовой базе.

```bash
# API должен быть запущен (см. «Запуск локально»)
cd tests/HisobNavo.E2E
npm ci
npx playwright install chromium   # один раз
npm test                          # smoke + flow; при ошибке код выхода 1
```

Переменные окружения:

- `E2E_BASE_URL` — адрес приложения, по умолчанию `http://localhost:5101`;
- `E2E_OUT` — папка для скриншотов, по умолчанию `tests/HisobNavo.E2E/artifacts`.

Шаг, который не прошёл, сохраняет скриншот `*-fail-*.png`.

## Развёртывание (Docker Compose)

```bash
cp .env.example .env      # заполнить POSTGRES_PASSWORD, JWT_SIGNING_KEY, при необходимости Telegram
docker compose up -d --build
```

Сервис `migrate` применяет EF-бандл миграций до старта `api`. В production API ожидает TLS-терминацию на reverse proxy: заголовки `X-Forwarded-*` обрабатываются. Для Telegram в production рекомендуется режим `Webhook` с `WebhookSecret`.

## Документация

- [docs/specs](docs/specs) — техническое задание V1–V6
- [docs/research](docs/research/market-research.md) — исследование рынка и анализ ТЗ «Тетрадь продавца»
- [docs/adr](docs/adr) — архитектурные решения
- [docs/operations/backup.md](docs/operations/backup.md) — резервное копирование и восстановление
- [CHANGELOG.md](CHANGELOG.md) — история версий
