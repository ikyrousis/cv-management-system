using CVManagement.Abstractions;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CVManagement.Data;

/// Opens the sealed values of one row with the tenant of that row. Every protected value that is read goes
/// through here, so this is also where a refused one is logged.
internal sealed class RowOpener(ApplicationDbContext context, string table, int rowId, int tenantId)
{
    public ProtectedText Text(ProtectedText value)
        => Open(() => (ProtectedText)context.Encryptor.DecryptString(value.Payload!, tenantId, value.Column!)).For(tenantId);

    public ProtectedText? OptionalText(ProtectedText? value) => value is null ? null : Text(value);

    public ProtectedBytes? OptionalBytes(ProtectedBytes? value)
        => value is null ? null : Open(() => (ProtectedBytes)context.Encryptor.DecryptBytes(value.Payload!, tenantId, value.Column!)).For(tenantId);

    /// Every protected value of a candidate that was loaded.
    public void Open(Candidate candidate)
    {
        candidate.FirstName = Text(candidate.FirstName);
        candidate.LastName = Text(candidate.LastName);
        candidate.Email = Text(candidate.Email);
        candidate.Mobile = OptionalText(candidate.Mobile);
        candidate.CVFileName = OptionalText(candidate.CVFileName);
        candidate.CVFile = OptionalBytes(candidate.CVFile);
    }

    private T Open<T>(Func<T> decrypt)
    {
        try
        {
            return decrypt();
        }
        catch (DecryptionFailedException failure)
        {
            DecryptionFailureLog.Write(context.GetService<ILoggerFactory>().CreateLogger(typeof(DecryptionFailureLog)), table, rowId, failure);
            throw;
        }
    }
}
