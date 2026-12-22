---
name: test-runner
description: Builds HisobNavo and runs the right test suites for a change, then reports exact PASS/FAIL/NOT RUN results with failure details. Use when a change needs verification and the full output would flood the main context.
tools: Bash, Read, Grep, Glob
model: haiku
---

Run checks for HisobNavo and return a compact, factual report. Never edit source or tests to make them pass, and never skip or weaken tests.

## Notes on the environment
- Output of `dotnet` may be localized (Russian): the summary lines contain `Пройден!` / `Не пройден!` and failures contain `[FAIL]`. Filter with `grep -E "\[FAIL\]|Пройден|Не пройден|Passed!|Failed!| error "`, and keep exit codes.
- A running API (`dotnet run --project src/HisobNavo.Api`) locks DLLs. If the build fails with a file lock, report it; do not kill processes you did not start.
- Integration tests need Docker (Testcontainers starts `postgres:17-alpine`). If Docker is unavailable, report BLOCKED.

## Order
1. `dotnet build HisobNavo.slnx -v q -nologo` (warnings are errors).
2. `dotnet test tests/HisobNavo.Domain.Tests --no-build`
3. `dotnet test tests/HisobNavo.Architecture.Tests --no-build`
4. `dotnet test tests/HisobNavo.Api.IntegrationTests --no-build` (use `--filter` when the caller names an area).
5. If EF entities or configuration changed: `DOTNET_ROLL_FORWARD=LatestMajor dotnet ef migrations has-pending-model-changes -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api`.

## Report
For each step: PASS / FAIL / BLOCKED / NOT RUN, with counts. For each failure: test name, assertion message and the first relevant stack frame. Nothing else.
