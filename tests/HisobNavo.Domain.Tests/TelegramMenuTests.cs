using HisobNavo.Application.Common;
using HisobNavo.Application.Notifications;

namespace HisobNavo.Domain.Tests;

public sealed class TelegramMenuTests
{
    [Theory]
    [InlineData("menu_balance", "/balance")]
    [InlineData("menu_history", "/history")]
    [InlineData("menu_help", "/help")]
    public void Menu_buttons_map_to_commands_in_every_language(string key, string command)
    {
        foreach (var texts in BotTexts.All.Values)
        {
            Assert.Equal(command, TelegramBotService.MenuCommand(texts[key]));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/balance")]
    [InlineData("ABCD1234")]
    [InlineData("баланс")]
    public void Other_text_is_not_a_menu_command(string text) => Assert.Null(TelegramBotService.MenuCommand(text));
}
