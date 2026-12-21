Depends: 02
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/WalkUp/RegisterAdjustVoidClosedTests.cs
Requires: project/specs/reports/03.md

# 03 - register Adjust and Void must lock and recheck the order (roadmap item 3)

`WalkUpRegisterService.cs` (`api/src/HamptonHawksPlantSales.Infrastructure/Services/`): adjust (~lines 258-272) and void
(~lines 388-410) check `Status == Draft` once before their transaction, never lock the order row inside, and never recheck.
Close locks the order row (~line 483), so a Close that commits mid-adjust leaves a Complete order whose quantity changed.
`ScanIntoDraftInternalAsync` (~lines 116-144) already does it right: copy its pattern.

Do: inside each of the two transactions, after the existing line/plant/inventory locks, call the same
`WalkUpRowLocks.LockOrdersAsync(...)` it uses, reload the order status, and if it is no longer Draft throw the same
exception/message the pre-check uses (keep the pre-check). Keep the lock order identical to the scan path (see the lock-order
rule in CLAUDE.md; do not reorder existing locks).

Tests in `WalkUp/RegisterAdjustVoidClosedTests.cs`: InMemory cannot race, so test the recheck deterministically:
- Test_01 adjust on an order already Complete is refused, line qty and inventory unchanged;
- Test_02 void on an order already Complete refused, inventory unchanged;
- Test_03 adjust on a Cancelled order refused;
- Test_04 adjust and void on a real Draft still work (qty and inventory change as before).
Also add one race test to `api/tests/HamptonHawksPlantSales.PostgresTests/` named `RegisterAdjustCloseRaceTests.cs`
modelled on `RegisterDraftLifecycleRaceTests.cs` (it skips unless HH_POSTGRES_TESTS=1, which you must not set): adjust staged
against Close, asserting the adjusted order never ends Complete with changed quantity. It only needs to compile here.
