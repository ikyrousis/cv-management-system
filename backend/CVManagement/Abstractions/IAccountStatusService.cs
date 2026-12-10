namespace CVManagement.Abstractions;

/// One read of the account table behind an authenticated request: does the row still exist, and
/// is it active? Existence and activation are the two states an access token must not outlive, so
/// the bearer validation path asks this per request. The implementation projects a single bit; no
/// protected column is read or decrypted on the way.
public interface IAccountStatusService
{
    Task<bool> AcceptsRequestsAsync(int userId, CancellationToken cancellationToken = default);
}
