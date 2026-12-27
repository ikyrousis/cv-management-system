namespace CVManagement.Abstractions;

/// Account work that a request accepted but did not do. Classes rather than records on purpose: a
/// record prints its values, and an address, digest or password hash must never reach a log line.
public abstract class AccountJob;

/// Create the account, its tenant and its verification credential if the address is new.
public sealed class RegisterAccountJob(string email, byte[] lookupHash, string passwordHash) : AccountJob
{
    public string Email { get; } = email;

    public byte[] LookupHash { get; } = lookupHash;

    public string PasswordHash { get; } = passwordHash;
}

/// Send a fresh verification link if the address belongs to an unverified account.
public sealed class ResendVerificationJob(byte[] lookupHash) : AccountJob
{
    public byte[] LookupHash { get; } = lookupHash;
}

/// Send a password reset link if the address belongs to a verified account.
public sealed class SendResetLinkJob(byte[] lookupHash) : AccountJob
{
    public byte[] LookupHash { get; } = lookupHash;
}

/// Everything that depends on whether an address has an account runs behind this queue, so the
/// response time cannot depend on it either.
public interface IAccountJobQueue
{
    /// False when the queue is full or closing. The caller must say so: nothing was accepted. That
    /// answer is safe to show because it is given before the address is looked up.
    bool TryEnqueue(AccountJob job);
}
