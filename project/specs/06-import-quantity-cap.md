Depends: 05
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/Import/ImportQuantityCapTests.cs
Requires: project/specs/reports/06.md

# 06 - order import must apply the quantity cap (roadmap item 12)

`OrderImportHandler.cs` (`api/src/HamptonHawksPlantSales.Infrastructure/Services/`) ~line 262 only checks qty >= 1. A shared
rule `LineQuantity` (search Core for `LineQuantity`, min 1 max 10,000) applies to every other route. A typo like 50000
imports and starves availability; huge values overflow int sums in `InventoryProtectionService`.

Do: reject a row whose quantity is above `LineQuantity.Max` the same way the existing too-small quantity is rejected (same
issue type if it fits, else follow how other invalid rows are recorded; message names the limit). The row is skipped, the
rest of the file still imports. Also make sure a non-integer or overflowing quantity cell (e.g. 99999999999) does not throw.

Tests in `Import/ImportQuantityCapTests.cs` (copy setup from existing import handler tests):
- Test_01 qty 10000 imports; Test_02 qty 10001 is rejected with an issue; Test_03 qty 50000 row skipped while a valid
  row in the same file imports; Test_04 qty 99999999999 does not throw and is recorded as an issue; Test_05 qty 0 still rejected.
