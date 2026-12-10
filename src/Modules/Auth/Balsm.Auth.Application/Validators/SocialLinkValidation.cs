using Balsm.Infrastructure.Auth;
using FluentValidation;

namespace Balsm.Auth.Application.Validators;

/// <summary>
/// Shape limits shared by the account-link requests. Each failure carries the
/// <c>error.code</c> the 400 answers with; the handlers re-check the ticket itself.
/// </summary>
public static class SocialLinkValidation
{
    /// <summary>The ticket is a 43-character base64url token; anything far longer is not one.</summary>
    public const int MaxTicketLength = 128;
    public const int MaxEmailLength = 254;
    public const int MaxDeviceLabelLength = 128;
    public const int MaxLanguageLength = 64;
    public const int MaxTimeZoneLength = 64;
    public const int CodeLength = 6;

    public const string InvalidTicket = "InvalidTicket";
    public const string InvalidCodeFormat = "InvalidCodeFormat";
    public const string InvalidEmail = "InvalidEmail";
    public const string DeviceIdRequired = "DeviceIdRequired";
    public const string InvalidDeviceLabel = "InvalidDeviceLabel";
    public const string InvalidLanguage = "InvalidLanguage";
    public const string InvalidTimeZone = "InvalidTimeZone";

    public static void Ticket<T>(IRuleBuilder<T, string> rule) => rule
        .Must(ticket => !string.IsNullOrWhiteSpace(ticket) && ticket.Length <= MaxTicketLength)
        .WithErrorCode(InvalidTicket).WithMessage($"ticket is required, at most {MaxTicketLength} characters.");

    /// <summary>Six digits once read the way <see cref="OtpCode.Normalize"/> reads a typed or pasted code.</summary>
    public static void Code<T>(IRuleBuilder<T, string> rule) => rule
        .Must(code => OtpCode.Normalize(code) is { Length: CodeLength } digits && digits.All(char.IsAsciiDigit))
        .WithErrorCode(InvalidCodeFormat).WithMessage("code must be the 6 digits from the email.");

    public static void DeviceId<T>(IRuleBuilder<T, Guid> rule) => rule
        .NotEmpty().WithErrorCode(DeviceIdRequired).WithMessage("device_id is required.");

    public static void DeviceLabel<T>(IRuleBuilder<T, string> rule) => rule
        .MaximumLength(MaxDeviceLabelLength)
        .WithErrorCode(InvalidDeviceLabel).WithMessage($"device_label is at most {MaxDeviceLabelLength} characters.");

    public static void TimeZone<T>(IRuleBuilder<T, string?> rule) => rule
        .MaximumLength(MaxTimeZoneLength)
        .WithErrorCode(InvalidTimeZone).WithMessage($"time_zone is at most {MaxTimeZoneLength} characters.");
}
