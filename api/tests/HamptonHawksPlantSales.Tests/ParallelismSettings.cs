using Xunit;

// AdminPinGuard keeps process-wide static lockout state; tests that push it to its
// limit must not interleave with other classes that use a valid PIN.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
