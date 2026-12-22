using HisobNavo.Domain.Common;
using HisobNavo.Domain.Platform;
using HisobNavo.Web.Services;

namespace HisobNavo.Domain.Tests;

public class SupportAndHelpTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static SupportTicket NewTicket() => new(Guid.NewGuid(), Guid.NewGuid(), "  Printer  ", "Receipt is blank", Now);

    [Fact]
    public void New_ticket_is_open_and_trimmed()
    {
        var t = NewTicket();
        Assert.Equal(SupportTicketStatus.Open, t.Status);
        Assert.Equal("Printer", t.Subject);
        Assert.Null(t.Reply);
    }

    [Theory]
    [InlineData("", "text", ErrorCodes.SupportSubjectRequired)]
    [InlineData("subject", "  ", ErrorCodes.SupportMessageRequired)]
    public void Ticket_requires_subject_and_message(string subject, string message, string code)
    {
        var ex = Assert.Throws<DomainException>(() => new SupportTicket(Guid.NewGuid(), Guid.NewGuid(), subject, message, Now));
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public void Subject_longer_than_limit_is_rejected()
    {
        var ex = Assert.Throws<DomainException>(() =>
            new SupportTicket(Guid.NewGuid(), Guid.NewGuid(), new string('x', SupportTicket.SubjectMaxLength + 1), "m", Now));
        Assert.Equal(ErrorCodes.SupportSubjectRequired, ex.Code);
    }

    [Fact]
    public void Answer_then_close_and_closed_ticket_is_read_only()
    {
        var t = NewTicket();
        var admin = Guid.NewGuid();
        t.Answer(admin, "Check paper", Now.AddHours(1));
        Assert.Equal(SupportTicketStatus.Answered, t.Status);
        Assert.Equal(admin, t.RepliedBy);
        Assert.Equal(Now.AddHours(1), t.RepliedAt);

        t.Close(Now.AddHours(2));
        Assert.Equal(SupportTicketStatus.Closed, t.Status);
        Assert.Equal(ErrorCodes.SupportTicketClosed, Assert.Throws<DomainException>(() => t.Answer(admin, "more", Now)).Code);
        Assert.Equal(ErrorCodes.SupportTicketClosed, Assert.Throws<DomainException>(() => t.Close(Now)).Code);
    }

    [Fact]
    public void Every_help_article_has_title_and_body_in_dictionary()
    {
        Assert.True(HelpArticles.All.Count >= 8);
        Assert.Equal(HelpArticles.All.Count, HelpArticles.All.Select(a => a.Id).Distinct().Count());
        var missing = HelpArticles.All.SelectMany(a => new[] { a.TitleKey, a.BodyKey }).Where(k => !UiTexts.Entries.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    [Theory]
    [InlineData("ru", "штрихкод", "pos")]
    [InlineData("en", "TELEGRAM", "telegram")]
    [InlineData("tg", "навбат", "pos")]
    [InlineData("uz", "sinxron", "offline")]
    public void Help_search_matches_localized_text_case_insensitively(string lang, string query, string expectedId)
    {
        Assert.Contains(HelpArticles.Search(lang, query), a => a.Id == expectedId);
    }

    [Fact]
    public void Help_search_with_empty_query_returns_all_and_unknown_returns_none()
    {
        Assert.Equal(HelpArticles.All.Count, HelpArticles.Search("ru", "  ").Count);
        Assert.Empty(HelpArticles.Search("ru", "zzz-no-such-text"));
    }
}
