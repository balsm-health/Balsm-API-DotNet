using Balsm.Auth.Application.Commands;
using FluentValidation;
using static Balsm.Auth.Application.Validators.SocialLinkValidation;

namespace Balsm.Auth.Application.Validators;

/// <summary>Shape checks for <c>POST /auth/social/link/separate</c>.</summary>
public sealed class CreateSeparateSocialAccountCommandValidator : AbstractValidator<CreateSeparateSocialAccountCommand>
{
    public CreateSeparateSocialAccountCommandValidator()
    {
        Ticket(RuleFor(x => x.Ticket));
        DeviceId(RuleFor(x => x.DeviceId));
        DeviceLabel(RuleFor(x => x.DeviceLabel));
    }
}
