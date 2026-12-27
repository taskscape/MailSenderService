using System.Net.Mail;

namespace MailService.Api.Infrastructure;

public static class EmailAddressValidator
{
    /// <summary>
    /// Checks that a value is a bare e-mail address, without a display name or anything the parser would rewrite.
    /// </summary>
    public static bool IsValid(string emailAddress) =>
        MailAddress.TryCreate(emailAddress, out var parsedAddress) &&
        string.Equals(parsedAddress.Address, emailAddress, StringComparison.OrdinalIgnoreCase);
}
