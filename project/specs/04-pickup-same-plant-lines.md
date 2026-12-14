Depends: 03
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/Services/PickupDuplicatePlantLineTests.cs
Requires: project/specs/reports/04.md

# 04 - pickup scan and undo with two lines for the same plant (roadmap item 4)

`FulfillmentService.cs` (`api/src/HamptonHawksPlantSales.Infrastructure/Services/`): the scan (~lines 142-144, 184-185) and
undo (~lines 509-525) pick `FirstOrDefaultAsync(l => l.OrderId == X && l.PlantCatalogId == Y)` with no ordering. An order
can legally hold two lines of one plant (imports create one line per row). Scan then keeps reporting "already fully
fulfilled" on a full line while another has units left; undo can select a line with QtyFulfilled 0, reverse nothing, yet
soft-delete the event.

Do:
- Scan: among that order's lines for the plant, pick the oldest (`CreatedAt`, then `Id`) with `QtyFulfilled < QtyOrdered`;
  only report "already fully fulfilled" when every such line is full. Apply to every place in the scan and manual-fulfil
  paths that selects the line (read the file; do not change refusals for other reasons).
- Undo: pick the newest line of that plant (`CreatedAt` desc) with `QtyFulfilled > 0`; if none, refuse with the existing
  "nothing to undo" style error and do NOT soft-delete the event.
- Keep all existing locking calls and lock order; adapt them to the chosen line.

Tests in `Services/PickupDuplicatePlantLineTests.cs` (copy FulfillmentService test setup):
- Test_01 order lines A(qty2, fulfilled 2) and B(qty1, 0) same plant: scan fulfils B (old code: refuses);
- Test_02 both full: scan refuses "already fully fulfilled";
- Test_03 two lines each qty1 fulfilled 0: successive scans fill the older then the newer;
- Test_04 undo when only line B has QtyFulfilled>0 reverses B and restores 1 unit of stock (old code can pick a 0 line);
- Test_05 single-line orders behave as before (scan, undo).
