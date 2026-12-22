using Balsm.Auth.Application.Commands;
using FluentValidation;
using static Balsm.Auth.Application.Validators.SocialLinkValidation;

namespace Balsm.Auth.Application.Validators;

/// <summary>Shape checks for <c>POST /auth/social/link/code</c>; a blank email counts as none.</summary>
public sealed class SendSocialLinkCodeCommandValidator : AbstractValidator<SendSocialLinkCodeCommand>
{
    public SendSocialLinkCodeCommandValidator()
    {
        Ticket(RuleFor(x => x.Ticket));
        RuleFor(x => x.Email)
            .Must(email => email!.Trim() is { Length: <= MaxEmailLength } address && EmailShape.IsValid(address))
            .When(x => !string.IsNullOrWhiteSpace(x.Email))
            .WithErrorCode(InvalidEmail).WithMessage($"email must be an address of at most {MaxEmailLength} characters.");
        RuleFor(x => x.Language)
            .MaximumLength(MaxLanguageLength)
            .WithErrorCode(InvalidLanguage).WithMessage($"language is at most {MaxLanguageLength} characters.");
    }
}

/// <summary>FluentValidation's own address check (one <c>@</c>, text on both sides), reused for a trimmed value.</summary>
internal static class EmailShape
{
    private static readonly InlineValidator<string> Validator = CreateValidator();

    public static bool IsValid(string address) => Validator.Validate(address).IsValid;

    private static InlineValidator<string> CreateValidator()
    {
        var validator = new InlineValidator<string>();
        validator.RuleFor(x => x).EmailAddress();
        return validator;
    }
}
