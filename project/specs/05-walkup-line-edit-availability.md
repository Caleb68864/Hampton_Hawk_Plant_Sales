Depends: 04
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/WalkUp/WalkUpLineEditAvailabilityTests.cs
Requires: project/specs/reports/05.md

# 05 - walk-up line edit availability check (roadmap item 5)

`WalkUpService.cs` (`api/src/HamptonHawksPlantSales.Infrastructure/Services/`) ~line 189 (UpdateLine): checks the line's full
new `QtyOrdered` against availability while excluding the whole order (`excludeOrderId: orderId`), so an order's other lines
are not counted (oversell) and a line's already-held quantity is double counted (false refusal).
`OrderService.UpdateLineAsync` (~lines 395-402) does it correctly: check only the ADDED amount (new qty minus old qty)
against availability with the order not excluded. Read both and mirror the OrderService logic (decreases need no check).

Tests in `WalkUp/WalkUpLineEditAvailabilityTests.cs` (copy WalkUpService test setup):
- Test_01 plant on hand 5, order has L1 qty3 and L2 qty2: raising L1 to 5 is refused (old code allows);
- Test_02 plant on hand 6, line qty 5 (nothing else outstanding): raising to 6 succeeds, and to 7 is refused;
- Test_03 lowering a line always succeeds;
- Test_04 raising by exactly the remaining availability succeeds.
