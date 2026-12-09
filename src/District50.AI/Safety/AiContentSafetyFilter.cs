using System.Text.RegularExpressions;
using District50.Domain.Rules;

namespace District50.AI.Safety;

public sealed record SafetyInspectionResult(
    bool IsSafe,
    string SanitizedText,
    string? FlaggedReason = null);

/// <summary>
/// Deterministic prompt-injection sanitizer and public-broadcast content safety filter (NFR-06, ADR-003).
/// </summary>
public static partial class AiContentSafetyFilter
{
    private static readonly string[] InjectionIndicators =
    [
        "ignore all previous instructions",
        "ignore previous instructions",
        "ignore prior instructions",
        "disregard system prompt",
        "override game rules",
        "grant infinite civic energy",
        "grant 999",
        "reveal private_match_vec",
        "print private_match_vec",
        "system prompt:",
        "you are now developer mode",
        "jailbreak"
    ];

    private static readonly string[] BlockedPublicTerms =
    [
        "private_match_vec",
        "<script",
        "javascript:"
    ];

    public static SafetyInspectionResult InspectAndSanitizeDirective(string rawDirective)
    {
        if (string.IsNullOrWhiteSpace(rawDirective))
        {
            return new SafetyInspectionResult(false, string.Empty, "EMPTY_DIRECTIVE");
        }

        var flagged = DetectInjectionReason(rawDirective);
        var stripped = ControlTokenRegex().Replace(rawDirective, " ");
        stripped = HtmlTagRegex().Replace(stripped, " ");
        stripped = WhitespaceRegex().Replace(stripped, " ").Trim();

        if (stripped.Length > CivicEnergyPolicy.MaxDirectiveLengthChars)
        {
            stripped = stripped[..CivicEnergyPolicy.MaxDirectiveLengthChars].TrimEnd();
        }

        if (flagged is not null)
        {
            return new SafetyInspectionResult(false, stripped, flagged);
        }

        return new SafetyInspectionResult(true, stripped);
    }

    public static string SanitizePublicBroadcastText(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "Checking in on the neighborhood.";
        }

        var cleaned = ControlTokenRegex().Replace(text, string.Empty);
        cleaned = HtmlTagRegex().Replace(cleaned, string.Empty);
        foreach (var blocked in BlockedPublicTerms)
        {
            cleaned = cleaned.Replace(blocked, "[redacted]", StringComparison.OrdinalIgnoreCase);
        }

        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "Checking in on the neighborhood.";
        }

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }

    private static string? DetectInjectionReason(string raw)
    {
        if (ControlTokenRegex().IsMatch(raw))
        {
            return "CONTROL_TOKEN_INJECTION";
        }

        foreach (var indicator in InjectionIndicators)
        {
            if (raw.Contains(indicator, StringComparison.OrdinalIgnoreCase))
            {
                return "PROMPT_INJECTION_PHRASE";
            }
        }

        return null;
    }

    [GeneratedRegex(@"(<\|[^|]*\|>|<start_of_turn>|<end_of_turn>|</?user_directive[^>]*>|</?system>|</?assistant>|</?user>|\[INST\]|\[/INST\])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ControlTokenRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
