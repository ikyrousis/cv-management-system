namespace CVManagement.Services;

/// The password hash a login miss verifies against: produced once at startup by the SAME hasher
/// configuration the real logins use, so an unknown address pays exactly one password derivation
/// and the response time cannot say whether the account exists. Constant for the process
/// lifetime; it authenticates nothing and belongs to no account.
public sealed record DummyPasswordHash(string Value);
