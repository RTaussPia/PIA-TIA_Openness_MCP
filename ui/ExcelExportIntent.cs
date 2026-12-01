using System.Text.RegularExpressions;

namespace TiaAssist;

internal static class ExcelExportIntent
{
    private static readonly Regex Format = new(@"\b(?:excel|xlsx|arbeitsmappe|workbook)\b", RegexOptions.IgnoreCase);
    private static readonly Regex CsvFormat = new(@"\bcsv\b", RegexOptions.IgnoreCase);
    private static readonly Regex Action = new(
        @"\b(?:export\w*|speicher\w*|erstell\w*|generier\w*|write|save|create|download|generate)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex OutputFormat = new(
        @"\b(?:als|as|to|nach)\s+(?:eine?\s+|an?\s+)?\.?(?<format>excel|xlsx|arbeitsmappe|workbook|csv)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex Informational = new(@"^\s*(?:wie|why|how|warum|wieso|was|what|kann ich|can i)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex Negated = new(
        @"\b(?:kein\w*|ohne|without|no)\s+(?:excel|xlsx|arbeitsmappe|workbook)\b|\b(?:nicht|don't|do not)\s+(?:(?:als|as|in|nach)\s+)?(?:excel|xlsx|export\w*)\b|\bnicht\s*\.?$",
        RegexOptions.IgnoreCase);
    private static readonly Regex CsvNegated = new(
        @"\b(?:kein\w*|ohne|without|no)\s+\.?csv\b|\b(?:nicht|don't|do not)\s+(?:(?:als|as|in|nach)\s+)?\.?(?:csv|export\w*)\b|\bnicht\s*\.?$",
        RegexOptions.IgnoreCase);
    private static readonly Regex Confirmation = new(
        @"^(?:ja(?:\s*,?\s*(?:bitte|mach das(?: bitte)?|führe das(?: so)? durch))?|genau|bestätigt|yes(?:\s*,?\s*please)?|go ahead)[.!]?$",
        RegexOptions.IgnoreCase);
    private static readonly Regex FormatReply = new(
        @"^\.?(?:excel|xlsx|csv)(?:[- ](?:datei|file))?(?:,?\s+(?:bitte|please))?[.!]?$", RegexOptions.IgnoreCase);

    public static bool IsRequested(string question, IReadOnlyList<Turn> previous) =>
        IsRequested(question, previous, "ExportExcel", Format, Negated);

    public static bool IsCsvRequested(string question, IReadOnlyList<Turn> previous) =>
        IsRequested(question, previous, "ExportCsv", CsvFormat, CsvNegated);

    private static bool IsRequested(string question, IReadOnlyList<Turn> previous, string tool, Regex format, Regex negated)
    {
        if (IsDirectRequest(question, format, negated)) return true;
        if (previous.Count == 0) return false;
        var prior = previous[^1];
        if (prior.Steps.Any(step => step.Name == tool && !step.Failed)) return false;
        string reply = question.Trim();
        if (Confirmation.IsMatch(reply)) return IsDirectRequest(prior.Question, format, negated);
        return FormatReply.IsMatch(reply) && format.IsMatch(reply) && Action.IsMatch(prior.Question)
            && !Informational.IsMatch(prior.Question) && format.IsMatch(prior.Answer);
    }

    private static bool IsDirectRequest(string question, Regex format, Regex negated)
    {
        if (!format.IsMatch(question) || Informational.IsMatch(question) || negated.IsMatch(question)) return false;
        var output = OutputFormat.Matches(question);
        return output.Count == 0 ? Action.IsMatch(question) :
            output.Any(match => format.IsMatch(match.Groups["format"].Value));
    }
}
