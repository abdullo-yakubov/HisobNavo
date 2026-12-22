---
name: run-app
description: Launch HisobNavo locally (API + Blazor PWA on http://localhost:5101) against a local PostgreSQL container and drive it with the Playwright smoke/flow scripts. Use when asked to run, start, screenshot or manually verify the app.
---

# Run HisobNavo locally

The API serves the Blazor WASM PWA from the same origin. Default profile: `http` → `http://localhost:5101`.

## 1. Database
Use an existing local PostgreSQL 17 container if one belongs to this project (`docker ps --filter name=hisobnavo`).
Never stop, remove or reset a database container you did not create, and never drop data without the user's approval.
If none exists, start one with a password you generate and do not print:

```bash
PGPW=$(openssl rand -hex 24)
docker run -d --name hisobnavo-dev-pg -e POSTGRES_PASSWORD="$PGPW" -e POSTGRES_DB=hisobnavo -p 55499:5432 postgres:17-alpine
```

To reuse an existing container's password without echoing it:

```bash
PGPW=$(docker inspect hisobnavo-dev-pg --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^POSTGRES_PASSWORD=//p')
```

## 2. Start the API (background)
Configuration comes from environment variables, so no secrets are written to files. In Development, migrations are applied on startup.

```bash
export ConnectionStrings__Default="Host=127.0.0.1;Port=55499;Database=hisobnavo;Username=postgres;Password=$PGPW"
export Jwt__SigningKey="$(head -c 48 /dev/urandom | base64)"
export Telegram__Mode=Disabled
dotnet run --project src/HisobNavo.Api --launch-profile http
```

Run it as a background task and wait until `curl -fsS http://localhost:5101/health/ready` returns 200 (the first start compiles the WASM app, which takes 1–2 minutes).
A new `Jwt__SigningKey` invalidates existing sessions, which is expected in dev.

## 3. Drive it
```bash
cd tests/HisobNavo.E2E
npm ci && npx playwright install chromium   # first time only
E2E_OUT=artifacts/run node smoke.js         # registers a new shop, visits every page at 360 px
node flow.js                                # debt, card payment, product, shift, POS sale
```
Every run registers a new shop, so use only a dev database. Look at the screenshots in `E2E_OUT`. A failing step saves `*-fail-*.png`.

## 4. Stop
Stop only the `dotnet run` task you started (by its task id). A running API locks build outputs, so stop it before `dotnet build` or `dotnet test`.

## Gotchas
- Console output is localized (ru): search for `Now listening on` / `Сейчас прослушивается` or simply poll `/health/ready`.
- CSP is strict (`SecurityHeaders.cs`): if the page is blank, check the browser console for CSP violations before anything else.
