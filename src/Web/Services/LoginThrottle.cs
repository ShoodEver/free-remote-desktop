namespace AvantRD.Web.Services;

// Admin login: 5 wrong passwords -> IP locked for 15 minutes.
public sealed class LoginThrottle() : AttemptThrottle(5, TimeSpan.FromMinutes(15));
