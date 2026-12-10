using System.ComponentModel.DataAnnotations;
using CVManagement.DTOs;
using CVManagement.Validation;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The auth request contracts, same style as the candidate contracts: the rules are declared on
/// the DTOs, so they hold for every caller, and the address is checked after trimming.
public sealed class AuthContractTests
{
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Password_Empty_IsRejected(string? raw)
    {
        Assert.Contains("Password", FieldsWithErrors(Validate(new LoginRequest { Email = "known@example.test", Password = raw! })));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("11-chars-ok")]
    public void Password_BelowMinimumLength_IsRejected(string raw)
    {
        Assert.Contains("Password", FieldsWithErrors(Validate(new LoginRequest { Email = "known@example.test", Password = raw })));
    }

    [Theory]
    [InlineData("twelve-chars")]
    [InlineData("a long passphrase with spaces")]
    [InlineData("with trailing spaces kept intact ")]
    public void Password_AtOrAboveMinimumLength_IsAccepted_Untrimmed(string raw)
    {
        // Spaces are legitimate password characters: the contract must accept them untrimmed.
        var request = new LoginRequest { Email = "known@example.test", Password = raw };

        AssertEmpty(Validate(request));
        Assert.Equal(raw, request.Password);
    }

    [Theory]
    [InlineData("  Mixed.Case@Example.test  ", "Mixed.Case@Example.test")]
    [InlineData("alice@example.test", "alice@example.test")]
    public void Email_IsTrimmedBeforeValidation(string raw, string stored)
    {
        var request = new LoginRequest { Email = raw, Password = "valid-password-1" };

        AssertEmpty(Validate(request));
        Assert.Equal(stored, request.Email);
    }

    [Theory]
    [InlineData("no")]
    [InlineData("not an email")]
    [InlineData("a@b")]
    [InlineData("usér@example.test")]
    public void Email_Invalid_IsRejected(string raw)
    {
        Assert.Contains("Email", FieldsWithErrors(Validate(new LoginRequest { Email = raw, Password = "valid-password-1" })));
    }

    [Theory]
    [InlineData("")]
    [InlineData("nope")]
    public void Register_MissingFields_AreRejected(string email)
    {
        var fields = FieldsWithErrors(Validate(new RegisterRequest { Email = email, Password = "short" }));

        Assert.Contains("Email", fields);
        Assert.Contains("Password", fields);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("t00much-letters-for-a-64-char-token-limit-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Verify_BadTokenField_IsRejected(string? raw)
    {
        Assert.Contains("Token", FieldsWithErrors(Validate(new VerifyRequest { Token = raw! })));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("short")]
    public void Close_MissingOrShortPassword_IsRejected(string? raw)
    {
        Assert.Contains("Password", FieldsWithErrors(Validate(new CloseAccountRequest { Password = raw! })));
    }

    [Fact]
    public void Close_CarriesNoIdentifiers_TheTargetIsTheCaller()
    {
        // The request type itself is the proof: one property, no id, no email, no tenant. The
        // route can only ever close the account behind the validated caller.
        Assert.Equal(
            new[] { nameof(CloseAccountRequest.Password) },
            typeof(CloseAccountRequest).GetProperties().Select(prop => prop.Name));
    }

    private static IList<ValidationResult> Validate(object model)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
        return results;
    }

    private static void AssertEmpty(IList<ValidationResult> results)
        => Assert.Empty(results);

    private static IEnumerable<string> FieldsWithErrors(IList<ValidationResult> results)
        => results.SelectMany(r => r.MemberNames);
}
