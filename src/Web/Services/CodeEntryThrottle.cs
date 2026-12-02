namespace AvantRD.Web.Services;

// User code entry: 10 wrong codes -> IP locked for 15 minutes.
public sealed class CodeEntryThrottle() : AttemptThrottle(10, TimeSpan.FromMinutes(15));
