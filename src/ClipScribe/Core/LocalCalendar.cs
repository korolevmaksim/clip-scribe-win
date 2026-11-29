using System.Globalization;
using System.Text.RegularExpressions;

namespace ClipScribe.Core;

internal sealed record CalendarEvent(string Title, DateTimeOffset Start, DateTimeOffset End, string[] Attendees);

internal static partial class LocalCalendar
{
    public static CalendarEvent[] Today(string path, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
        var info = new FileInfo(path);
        if (info.Length > 8_000_000) throw new InvalidOperationException("Choose a calendar file smaller than 8 MB.");
        var begin = new DateTimeOffset(now.ToLocalTime().Date);
        var end = new DateTimeOffset(now.ToLocalTime().Date.AddDays(1));
        return Parse(File.ReadAllText(path)).Where(item => item.End >= begin && item.Start < end)
            .OrderBy(item => item.Start).ToArray();
    }

    public static CalendarEvent? Match(IEnumerable<CalendarEvent> items, DateTimeOffset at) =>
        items.Where(item => item.Start <= at.AddMinutes(10) && item.End > at)
            .OrderBy(item => Math.Abs((item.Start - at).TotalMinutes)).FirstOrDefault();

    internal static IEnumerable<CalendarEvent> Parse(string file)
    {
        var lines = FoldedLine().Replace(file, "").Split('\n', StringSplitOptions.TrimEntries);
        var properties = new List<(string Key, string Parameters, string Value)>();
        var level = 0;
        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                properties.Clear();
                level = 1;
                continue;
            }
            if (level == 0) continue;
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase)) { level++; continue; }
            if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                level--;
                if (level == 0 && MakeEvent(properties) is { } item) yield return item;
                continue;
            }
            if (level != 1) continue;
            var colon = OutsideQuotes().Match(line);
            if (!colon.Success) continue;
            var prefix = line[..colon.Index];
            var split = prefix.IndexOf(';');
            properties.Add((split < 0 ? prefix.ToUpperInvariant() : prefix[..split].ToUpperInvariant(),
                split < 0 ? "" : prefix[(split + 1)..], line[(colon.Index + 1)..]));
        }
    }

    private static CalendarEvent? MakeEvent(List<(string Key, string Parameters, string Value)> properties)
    {
        if (properties.Any(item => item.Key == "STATUS" && item.Value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))) return null;
        var summary = properties.Find(item => item.Key == "SUMMARY");
        var start = properties.Find(item => item.Key == "DTSTART");
        var finish = properties.Find(item => item.Key == "DTEND");
        if (string.IsNullOrWhiteSpace(summary.Value) || Date(start.Value, start.Parameters) is not { } time) return null;
        var end = Date(finish.Value, finish.Parameters) ?? time.AddMinutes(30);
        if (end <= time) return null;
        var attendees = properties.Where(item => item.Key == "ATTENDEE").Select(item => Param(item.Parameters, "CN"))
            .Where(name => !string.IsNullOrWhiteSpace(name)).OfType<string>()
            .Select(name => Unescape(name).Replace('\n', ' ').Trim())
            .Select(name => name[..Math.Min(name.Length, 80)]).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToArray();
        return new CalendarEvent(Unescape(summary.Value).Replace('\n', ' '), time, end, attendees);
    }

    private static DateTimeOffset? Date(string? value, string parameters)
    {
        if (value is null || value.Length == 8) return null;
        if (value.EndsWith('Z') && DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)) return new DateTimeOffset(utc);
        if (!DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        if (Param(parameters, "TZID") is not { Length: > 0 } id) return new DateTimeOffset(local);
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) || zone.IsInvalidTime(local)) return null;
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static string? Param(string parameters, string name)
    {
        var match = Regex.Match(parameters, $@"(?:^|;){Regex.Escape(name)}=(?:""([^""]*)""|([^;]*))", RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(100));
        return match.Success ? (match.Groups[1].Success ? match.Groups[1] : match.Groups[2]).Value : null;
    }

    private static string Unescape(string text) => Regex.Replace(text, @"\\([nN,;\\])", match =>
        match.Groups[1].Value is "n" or "N" ? "\n" : match.Groups[1].Value);

    [GeneratedRegex(@"\r?\n[ \t]")]
    private static partial Regex FoldedLine();
    [GeneratedRegex(@":(?=(?:[^""]*""[^""]*"")*[^""]*$)", RegexOptions.None, 100)]
    private static partial Regex OutsideQuotes();
}
