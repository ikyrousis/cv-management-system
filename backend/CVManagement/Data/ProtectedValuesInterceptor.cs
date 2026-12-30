using CVManagement.Entities;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CVManagement.Data;

/// Opens the protected values of every candidate and account that EF Core loads. A value converter cannot:
/// it sees one column and never the tenant of the row. What a query selects without loading the entity
/// stays sealed until its repository opens it.
internal sealed class ProtectedValuesInterceptor : IMaterializationInterceptor
{
    public static readonly ProtectedValuesInterceptor Instance = new();

    private ProtectedValuesInterceptor()
    {
    }

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        var context = (ApplicationDbContext)materializationData.Context;

        if (entity is Candidate candidate)
        {
            var row = new RowOpener(context, "Candidates", candidate.Id, candidate.TenantId);
            candidate.FirstName = row.Text(candidate.FirstName);
            candidate.LastName = row.Text(candidate.LastName);
            candidate.Email = row.Text(candidate.Email);
            candidate.Mobile = row.OptionalText(candidate.Mobile);
            candidate.CVFileName = row.OptionalText(candidate.CVFileName);
            candidate.CVFile = row.OptionalBytes(candidate.CVFile);
        }
        else if (entity is User user)
        {
            var row = new RowOpener(context, "Users", user.Id, user.TenantId);
            user.Email = row.Text(user.Email);
            user.PasswordHash = row.Text(user.PasswordHash);
        }

        return entity;
    }
}
