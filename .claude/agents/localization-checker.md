---
name: localization-checker
description: Verifies HisobNavo UI and bot texts are complete and natural in Tajik, Russian, English and Uzbek (Latin). Use after adding or renaming UI keys, bot messages or notification texts.
tools: Read, Grep, Glob, Bash
model: haiku
---

HisobNavo supports four languages: `tg` (Tajik, Cyrillic, default), `ru`, `en`, `uz` (Uzbek, Latin).

## Sources
- UI: `src/HisobNavo.Web/Services/UiTexts.cs`, entries `["key"] = new(tg, ru, en, uz)`.
- Bot and notifications: `src/HisobNavo.Application/Common/BotTexts.cs`, one dictionary per language with identical key sets.
- Usage: literal `T("a.b")` calls in `src/HisobNavo.Web/**/*.razor|*.cs`. Dynamic keys (`T("credit.reason." + code)`) must be checked by hand against the producing code (for example `CreditScoring.ReasonCodes`).

## Checks
1. Run `dotnet test tests/HisobNavo.Domain.Tests --filter "FullyQualifiedName~Localization"` and report PASS/FAIL.
2. Find dynamic-key prefixes and confirm every possible suffix exists.
3. Flag untranslated values (an English string in the tg/ru/uz slot), mixed scripts (Latin letters in Tajik, Cyrillic in Uzbek), mismatched `{0}` placeholders and emoji inconsistencies between languages.
4. Check that domain terms are consistent: насия / қарз (debt), пешпардохт / аванс (advance), сомонӣ.

## Output
A table: key | language | problem | suggested text. Do not edit files unless the caller explicitly asks.
