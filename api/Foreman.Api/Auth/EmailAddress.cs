using System.Net.Mail;
using System.Text;

namespace Foreman.Api.Auth;

public static class EmailAddress
{
    /// <summary>The form used to compare addresses: trimmed, NFKC, lower case. No provider-specific tricks (Gmail dots).</summary>
    public static string Normalize(string email) =>
        email.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    public static bool IsValid(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var trimmed = email.Trim();
        if (trimmed.Length > 254) return false;
        // MailAddress also accepts "Name <a@b>"; require the bare address.
        return MailAddress.TryCreate(trimmed, out var parsed) && parsed.Address == trimmed;
    }
}
