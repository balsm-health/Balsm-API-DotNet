using Balsm.Auth.Application.Commands;
using FluentValidation;
using static Balsm.Auth.Application.Validators.SocialLinkValidation;

namespace Balsm.Auth.Application.Validators;

/// <summary>Shape checks for <c>POST /auth/social/link/verify</c>. A malformed code is
/// rejected here and does not use one of the ticket's tries.</summary>
public sealed class VerifySocialLinkCommandValidator : AbstractValidator<VerifySocialLinkCommand>
{
    public VerifySocialLinkCommandValidator()
    {
        Ticket(RuleFor(x => x.Ticket));
        Code(RuleFor(x => x.Code));
        DeviceId(RuleFor(x => x.DeviceId));
        DeviceLabel(RuleFor(x => x.DeviceLabel));
        TimeZone(RuleFor(x => x.TimeZone));
    }
}
