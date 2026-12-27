namespace CVManagement.Validation;

/// Bound from the AccountJobs configuration section: how many accepted registrations and resends
/// may wait for the worker before further ones are refused with 503. Validated at startup.
public sealed class AccountJobOptions
{
    public const string SectionName = "AccountJobs";

    public int Capacity { get; set; } = 200;
}
