using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Platform;

public enum SupportTicketStatus
{
    Open = 1,
    Answered = 2,
    Closed = 3,
}

/// <summary>
/// A shop's request to platform support. The shop writes the subject and message; a platform admin replies.
/// Either side can close it; a closed ticket is read-only.
/// </summary>
public sealed class SupportTicket : Entity, ITenantEntity
{
    public const int SubjectMaxLength = 150;
    public const int MessageMaxLength = 4000;

    private SupportTicket() { }

    public SupportTicket(Guid shopId, Guid createdBy, string subject, string message, DateTimeOffset now)
    {
        ShopId = shopId;
        CreatedBy = createdBy;
        Subject = Guard.Required(subject, ErrorCodes.SupportSubjectRequired, SubjectMaxLength);
        Message = Guard.Required(message, ErrorCodes.SupportMessageRequired, MessageMaxLength);
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid CreatedBy { get; private set; }
    public string Subject { get; private set; } = string.Empty;
    public string Message { get; private set; } = string.Empty;
    public SupportTicketStatus Status { get; private set; } = SupportTicketStatus.Open;
    public string? Reply { get; private set; }
    public Guid? RepliedBy { get; private set; }
    public DateTimeOffset? RepliedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Answer(Guid adminId, string reply, DateTimeOffset now)
    {
        EnsureNotClosed();
        Reply = Guard.Required(reply, ErrorCodes.SupportMessageRequired, MessageMaxLength);
        RepliedBy = adminId;
        RepliedAt = now;
        Status = SupportTicketStatus.Answered;
        UpdatedAt = now;
    }

    public void Close(DateTimeOffset now)
    {
        EnsureNotClosed();
        Status = SupportTicketStatus.Closed;
        UpdatedAt = now;
    }

    private void EnsureNotClosed()
    {
        if (Status == SupportTicketStatus.Closed)
        {
            throw DomainException.Conflict(ErrorCodes.SupportTicketClosed);
        }
    }
}
