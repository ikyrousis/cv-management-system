using System.Linq.Expressions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Repositories;

/// Single definition of entity-to-read-model mapping, used by both read and re-read paths.
internal static class Projections
{
    /// What the query selects; ToDto opens it.
    public static readonly Expression<Func<Candidate, SealedCandidate>> CandidateToSealed = c => new SealedCandidate(
        c.Id,
        c.LastName,
        c.FirstName,
        c.Email,
        c.Mobile,
        c.DegreeId,
        c.Degree != null ? c.Degree.Name : null,
        c.CVFileName,
        c.CVFile != null,
        c.CreationTime);

    /// The entity for a change, still sealed, with every column but the CV. A change needs none of it, and
    /// it can be 20 MB. Null there means "not loaded", and EF Core writes the column only if a CV is assigned.
    public static readonly Expression<Func<Candidate, Candidate>> CandidateWithoutCv = c => new Candidate
    {
        Id = c.Id,
        TenantId = c.TenantId,
        LastName = c.LastName,
        FirstName = c.FirstName,
        Email = c.Email,
        Mobile = c.Mobile,
        DegreeId = c.DegreeId,
        CVFileName = c.CVFileName,
        CVContentType = c.CVContentType,
        CreationTime = c.CreationTime
    };

    public static CandidateDto ToDto(SealedCandidate candidate, RowOpener row)
    {
        var firstName = row.Text(candidate.FirstName).Value;
        var lastName = row.Text(candidate.LastName).Value;

        return new CandidateDto
        {
            Id = candidate.Id,
            LastName = lastName,
            FirstName = firstName,
            FullName = $"{firstName} {lastName}",
            Email = row.Text(candidate.Email).Value,
            Mobile = row.OptionalText(candidate.Mobile)?.Value,
            DegreeId = candidate.DegreeId,
            DegreeName = candidate.DegreeName,
            CVFileName = row.OptionalText(candidate.CVFileName)?.Value,
            HasCV = candidate.HasCV,
            CreationTime = candidate.CreationTime
        };
    }

    public static readonly Expression<Func<Degree, DegreeDto>> DegreeToDto = d => new DegreeDto
    {
        Id = d.Id,
        Name = d.Name,
        CreationTime = d.CreationTime,
        CandidateCount = d.Candidates.Count
    };
}

/// A candidate as the read queries select it, without the CV itself.
internal sealed record SealedCandidate(
    int Id,
    ProtectedText LastName,
    ProtectedText FirstName,
    ProtectedText Email,
    ProtectedText? Mobile,
    int? DegreeId,
    string? DegreeName,
    ProtectedText? CVFileName,
    bool HasCV,
    DateTime CreationTime);
