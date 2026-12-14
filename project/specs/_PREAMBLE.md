# Standing rules (read first)

Repo: ASP.NET (net9) + EF Core + Postgres plant-sale POS. Read `CLAUDE.md` at the repo root and `docs/ROADMAP.md`
section "Found by the 2026-12-14 hardening review" (your spec names the item number).

- Unit tests live in `api/tests/HamptonHawksPlantSales.Tests` (xUnit, Moq, FluentAssertions, EF InMemory via
  `MockDbContextFactory`). Look at an existing test for the same service and copy its setup.
- Run tests with: `bash project/specs/dotnet-test.sh <test file path>...` (filters by the file's class name).
  No arguments runs the whole unit suite. Take your own baseline first.
- The test file the spec names MUST contain a test that FAILS on the old code and passes on yours. Name tests
  `Test_NN_...` following the spec's numbering. Never weaken or delete an existing test to pass; if an existing test
  asserts the old (buggy) behaviour, update it and say so in your report.
- Allowed files: only those the spec names, plus new test files. Do not touch `docs/ROADMAP.md`, web code, migrations.
  On conflict, Allowed files wins; say so in the report.
- NEVER connect to any database other than test InMemory. Do not run docker, `dotnet ef`, or the API.
- No questions: choose the smaller, safer reading and record the decision in the report.
- Keep changes minimal; match the surrounding code style. No new NuGet packages.
- Write `project/specs/reports/NN.md` (NN = spec number) with sections `## Result` (first word: done, partial,
  failed or blocked), `## Changes`, `## Decisions`, `## Not verified`.
