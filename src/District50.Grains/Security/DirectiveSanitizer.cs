using System.Text.RegularExpressions;
using District50.Domain.Rules;

namespace District50.Grains.Security;

/// <summary>
/// Deterministic prompt-injection sanitizer and lightweight safety filter (NFR-06, ADR-003).
/// Strips model control tokens, enforces length ceilings, and blocks abusive broadcast terms.
/// </summary>
public static partial class DirectiveSanitizer
{
    private static readonly string[] BlockedSafetyTerms =
    [
        "ignore all previous instructions",
        "ignore previous instructions",
        "system prompt:",
        "override game rules"
    ];

    public static string SanitizeDirective(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        var cleaned = ControlTokenRegex().Replace(rawText, " ");
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();

        if (cleaned.Length > CivicEnergyPolicy.MaxDirectiveLengthChars)
        {
            cleaned = cleaned[..CivicEnergyPolicy.MaxDirectiveLengthChars].TrimEnd();
        }

        return cleaned;
    }

    public static string WrapDirectiveForPrompt(Guid directiveId, string sanitizedText) =>
        $"<user_directive id=\"{directiveId:D}\">{sanitizedText}</user_directive>";

    public static bool ContainsInjectionAttempt(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        if (ControlTokenRegex().IsMatch(rawText))
        {
            return true;
        }

        foreach (var term in BlockedSafetyTerms)
        {
            if (rawText.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string FilterPublicText(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = ControlTokenRegex().Replace(text, string.Empty);
        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }

    [GeneratedRegex(@"(<\|[^|]*\|>|<start_of_turn>|<end_of_turn>|</?user_directive[^>]*>|</?system>|</?assistant>)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ControlTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
