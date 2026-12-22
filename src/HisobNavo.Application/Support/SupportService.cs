using HisobNavo.Application.Abstractions;
using HisobNavo.Contracts.Platform;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Support;

/// <summary>
/// Shop ↔ platform support tickets (V6). Any shop member may open a ticket; members with SettingsManage see
/// all tickets of the shop, others only their own. Platform admins see every shop's tickets and reply to them.
/// </summary>
public sealed class SupportService(IAppDbContext db, ICurrentUser current, IClock clock, IAuditWriter audit)
{
    public const int ListLimit = 100;

    public async Task<SupportTicketDto> CreateAsync(CreateSupportTicketRequest req, CancellationToken ct)
    {
        RequireShopMember();
        var ticket = new SupportTicket(current.ShopId, current.UserId, req.Subject, req.Message, clock.UtcNow);
        db.SupportTickets.Add(ticket);
        audit.Write(AuditActions.SupportTicketCreated, nameof(SupportTicket), ticket.Id);
        await db.SaveChangesAsync(ct);
        return ToDto(ticket, null);
    }

    public async Task<IReadOnlyList<SupportTicketDto>> ListAsync(CancellationToken ct)
    {
        RequireShopMember();
        var query = db.SupportTickets.AsNoTracking();
        if (!current.Has(Permission.SettingsManage))
        {
            query = query.Where(t => t.CreatedBy == current.UserId);
        }

        var list = await query.OrderByDescending(t => t.CreatedAt).Take(ListLimit).ToListAsync(ct);
        return list.Select(t => ToDto(t, null)).ToList();
    }

    public async Task CloseAsync(Guid id, CancellationToken ct)
    {
        RequireShopMember();
        var ticket = await db.SupportTickets.FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw DomainException.NotFound(ErrorCodes.SupportTicketNotFound);
        if (ticket.CreatedBy != current.UserId && !current.Has(Permission.SettingsManage))
        {
            throw DomainException.NotFound(ErrorCodes.SupportTicketNotFound);
        }

        ticket.Close(clock.UtcNow);
        audit.Write(AuditActions.SupportTicketClosed, nameof(SupportTicket), ticket.Id);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Platform admin: tickets of all shops, open ones first.</summary>
    public async Task<IReadOnlyList<SupportTicketDto>> AdminListAsync(bool includeClosed, CancellationToken ct)
    {
        await RequirePlatformAdminAsync(ct);
        var query = db.SupportTickets.IgnoreQueryFilters().AsNoTracking();
        if (!includeClosed)
        {
            query = query.Where(t => t.Status != SupportTicketStatus.Closed);
        }

        var rows = await query
            .Join(db.Shops.IgnoreQueryFilters(), t => t.ShopId, s => s.Id, (t, s) => new { Ticket = t, s.Name })
            .OrderByDescending(r => r.Ticket.CreatedAt)
            .Take(ListLimit * 2)
            .ToListAsync(ct);

        // Status order is applied in memory: enums are stored as text, so SQL ordering would be alphabetical.
        return rows.OrderBy(r => r.Ticket.Status).ThenBy(r => r.Ticket.CreatedAt).Select(r => ToDto(r.Ticket, r.Name)).ToList();
    }

    public async Task<SupportTicketDto> ReplyAsync(Guid id, SupportReplyRequest req, CancellationToken ct)
    {
        await RequirePlatformAdminAsync(ct);
        var ticket = await db.SupportTickets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw DomainException.NotFound(ErrorCodes.SupportTicketNotFound);
        ticket.Answer(current.UserId, req.Reply, clock.UtcNow);
        audit.Write(AuditActions.SupportTicketReplied, nameof(SupportTicket), ticket.Id, null, ticket.ShopId);
        await db.SaveChangesAsync(ct);
        return ToDto(ticket, null);
    }

    public async Task AdminCloseAsync(Guid id, CancellationToken ct)
    {
        await RequirePlatformAdminAsync(ct);
        var ticket = await db.SupportTickets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw DomainException.NotFound(ErrorCodes.SupportTicketNotFound);
        ticket.Close(clock.UtcNow);
        audit.Write(AuditActions.SupportTicketClosed, nameof(SupportTicket), ticket.Id, null, ticket.ShopId);
        await db.SaveChangesAsync(ct);
    }

    private void RequireShopMember()
    {
        if (!current.IsAuthenticated || current.ShopId == Guid.Empty)
        {
            throw DomainException.Forbidden();
        }
    }

    private async Task RequirePlatformAdminAsync(CancellationToken ct)
    {
        if (!current.IsAuthenticated || !await db.Users.AnyAsync(u => u.Id == current.UserId && u.IsPlatformAdmin, ct))
        {
            throw DomainException.Forbidden();
        }
    }

    private static SupportTicketDto ToDto(SupportTicket t, string? shopName) =>
        new(t.Id, t.Subject, t.Message, t.Status.ToString(), t.Reply, t.CreatedAt, t.RepliedAt, shopName);
}
