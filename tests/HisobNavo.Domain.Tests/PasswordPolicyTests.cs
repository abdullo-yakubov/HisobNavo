using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;

namespace HisobNavo.Domain.Tests;

public class PasswordPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ab1-xyz")]
    public void Too_short_or_missing_is_rejected_as_short(string? password) =>
        Assert.Equal(ErrorCodes.PasswordTooShort, PasswordPolicy.Validate(password));

    [Fact]
    public void Longer_than_max_is_rejected() =>
        Assert.Equal(ErrorCodes.PasswordTooShort, PasswordPolicy.Validate(new string('a', 64) + new string('b', 65)));

    [Theory]
    [InlineData("12345678")]
    [InlineData("87654321")]
    [InlineData("abcdefgh")]
    [InlineData("11111111")]
    [InlineData("abababab")]
    [InlineData("PASSWORD")]
    [InlineData("Qwerty123")]
    [InlineData("dushanbe")]
    public void Guessable_passwords_are_rejected_as_weak(string password) =>
        Assert.Equal(ErrorCodes.PasswordTooWeak, PasswordPolicy.Validate(password));

    [Fact]
    public void Password_containing_own_phone_is_rejected()
    {
        Assert.Equal(ErrorCodes.PasswordTooWeak, PasswordPolicy.Validate("x9012345y", "+992 90 901 2345"));
        Assert.Null(PasswordPolicy.Validate("x9012345y", "+992 93 111 2233"));
    }

    [Theory]
    [InlineData("Test-Passw0rd-123")]
    [InlineData("choy va non 2026")]
    [InlineData("Мағоза-Хуҷанд-7")]
    public void Reasonable_passwords_are_accepted(string password) =>
        Assert.Null(PasswordPolicy.Validate(password, "+992900000000"));

    [Fact]
    public void Ensure_throws_domain_exception_with_code()
    {
        var ex = Assert.Throws<DomainException>(() => PasswordPolicy.Ensure("12345678"));
        Assert.Equal(ErrorCodes.PasswordTooWeak, ex.Code);
    }
}
