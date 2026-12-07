namespace CVManagement.Validation;

/// Bound from the MailQueue configuration section: how many messages the in-process outbound
/// buffer holds before new ones are dropped. Validated at startup; it is deployment policy,
/// not a code constant.
public sealed class MailQueueOptions
{
    public const string SectionName = "MailQueue";

    public int Capacity { get; set; } = 1000;
}
