# ADR-0001: Модульный монолит на Clean Architecture

- Статус: принято
- Дата: 2026-12-22

## Контекст
Первая версия обслуживает небольшие магазины. Команда маленькая, развёртывание — один сервер. В ТЗ заложены этапы V1–V6: долги → POS → склад → отчёты → офлайн → AI и биллинг.

## Решение
Один процесс ASP.NET Core хостит API и Blazor WASM PWA. Код разделён на слои Domain, Application, Infrastructure, Api и Web, плюс общий проект Contracts. Бизнес-инварианты живут в Domain (фабрики `Operation`, `DebtPolicy`, `ReversalPolicy`, `DeductionCalculator`, `FefoAllocator`). Application оркестрирует сценарии и работает с БД через `IAppDbContext`.

Application ссылается на базовый пакет EF Core, но не на провайдер: так мы осознанно отказываемся от репозиториев поверх EF. Провайдер Npgsql и SQL-специфика остаются в Infrastructure.

## Последствия
- Простое развёртывание: один образ, одна БД.
- Направление зависимостей проверяют `HisobNavo.Architecture.Tests`.
- Если понадобится вынести модуль (например, Telegram-транспорт), границу уже задают Application-сервисы и outbox.
