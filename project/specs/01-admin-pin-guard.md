Depends: none
Locks: svc
Verify: api/tests/HamptonHawksPlantSales.Tests/Services/AdminPinGuardTests.cs
Requires: api/src/HamptonHawksPlantSales.Infrastructure/Services/AdminPinGuard.cs, project/specs/reports/01.md

# 01 - shared admin PIN check with lockout (roadmap item 1)

Three services each copy `TryAdminOverride(pin, reason)`: `OrderService.cs`, `WalkUpService.cs`,
`WalkUpRegisterService.cs` (all in `api/src/HamptonHawksPlantSales.Infrastructure/Services/`). Two use `pin != expectedPin`
(not constant time) and none count failures, so the PIN can be brute-forced through `X-Admin-Pin` override headers.

Do:
1. Create `AdminPinGuard.cs` (same folder), `public static class AdminPinGuard` with
   `public static bool TryOverride(string? pin, string? reason, string expectedPin)` implementing exactly the current
   `WalkUpRegisterService.TryAdminOverride` semantics (blank pin => false; empty expected or mismatch => throw
   `ValidationException("Invalid admin PIN.")` using the same ValidationException type those services use; valid pin with
   blank reason => throw "Admin reason is required for override."; else true) using `CryptographicOperations.FixedTimeEquals`.
2. Failure lockout: a static process-wide counter (lock-protected) of failed attempts; 30 failures within a 1-minute
   window (window starts at first failure) makes every further call with a non-blank pin throw
   `ValidationException("Too many admin PIN attempts. Try again in a minute.")` until the window lapses. A correct PIN
   does not reset or add to the count. Provide `internal static void ResetForTests()` and make it visible to the test project
   (use `InternalsVisibleTo` if not already, else make it public). Use an injectable `Func<DateTime>` static clock hook
   (`public static Func<DateTime> UtcNow`) so tests need no sleeping.
3. Replace the body of each of the three `TryAdminOverride` methods with a call to `AdminPinGuard.TryOverride(...)`
   keeping their signatures and expected-pin lookup (`APP_ADMIN_PIN` env, then `_configuration["AdminPin"]`).

Tests in `Services/AdminPinGuardTests.cs` (call `ResetForTests()` in constructor and Dispose):
- Test_01 correct pin + reason returns true; Test_02 blank pin returns false; Test_03 wrong pin throws "Invalid admin PIN.";
- Test_04 correct pin blank reason throws; Test_05 empty expected pin always throws;
- Test_06 after 30 wrong attempts the 31st call (even with the correct pin) throws the "Too many" message;
- Test_07 after the clock moves 61 seconds the correct pin works again;
- Test_08 correct pins never cause lockout (call 100 times).
- Test_09 (old code failing): a `WalkUpService` (or OrderService) line-add call with 31 wrong `X-Admin-Pin` values is refused
  with the "Too many" message on the 31st - copy an existing WalkUp or Order service test for setup.
