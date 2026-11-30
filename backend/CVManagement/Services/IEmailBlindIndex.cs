namespace CVManagement.Services;

/// The stored pair for an account email address: the canonical address to encrypt into User.Email and
/// its keyed digest to store in User.EmailLookupHash. Both members come from one Create call, so the
/// address and its digest can never be derived from differently normalized inputs. The LookupHash is
/// raw binary to match the varbinary(32) column, and a record's default ToString renders it as its
/// type name rather than as bytes, so an accidental log line cannot carry the digest.
public sealed record EmailIdentity(string Email, byte[] LookupHash);

/// The one seam that turns a raw account email address into its canonical stored form and its lookup
/// digest. No type outside this seam normalizes an address or computes its digest, so the address and
/// its digest cannot disagree about casing. Both operations reject a malformed address rather than
/// emit a digest for it.
public interface IEmailBlindIndex
{
    /// The canonical address paired with its digest, for every path that stores an address.
    EmailIdentity Create(string rawAddress);

    /// The digest alone, for login, duplicate detection and recovery.
    byte[] ForLookup(string rawAddress);
}
