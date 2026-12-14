Depends: 01
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/Orders/DraftStatusGuardTests.cs
Requires: project/specs/reports/02.md

# 02 - generic routes must not change a register Draft's status (roadmap item 2)

The register takes stock out at scan time; only `WalkUpRegisterService.CancelDraftAsync` (and Close) handle a Draft
correctly. These generic paths accept a walk-up Draft (`IsWalkUp && Status == Draft`) as the SOURCE of a status change:
- `OrderService.UpdateAsync` (`api/src/HamptonHawksPlantSales.Infrastructure/Services/OrderService.cs`, ~line 213)
- `OrderService.BulkSetStatusAsync` (~line 689)
- `FulfillmentService.ForceCompleteOrderAsync` (`.../Services/FulfillmentService.cs`, ~line 598)
Result: cancelling leaks stock; completing books an unpaid sale.

Do: in each path, if the order is a walk-up Draft and the requested change would alter its status, refuse with the
same ValidationException type those methods already use for refusals, message:
"Register drafts are closed or cancelled from the register (Close Sale / Cancel Sale), not here."
For `BulkSetStatusAsync`, follow how it already reports per-order refusals (skip with a reason, if that is its pattern);
do not abort the other orders. Updates to a Draft that do not change status stay allowed.

Tests in `Orders/DraftStatusGuardTests.cs` (copy setup from existing OrderService/FulfillmentService tests):
- Test_01 UpdateAsync Draft->Cancelled refused, status and inventory unchanged;
- Test_02 UpdateAsync Draft->Complete refused;
- Test_03 BulkSetStatus Cancelled over [draft, normal open order]: draft untouched/refused, normal order cancelled;
- Test_04 ForceCompleteOrderAsync on a Draft refused, order still Draft;
- Test_05 UpdateAsync on a Draft with unchanged status (e.g. notes) still succeeds;
- Test_06 non-walk-up order Open->Cancelled still works.
