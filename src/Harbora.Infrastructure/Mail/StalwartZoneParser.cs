using System.Text;

namespace Harbora.Infrastructure.Mail;

/// <summary>One resource record from a zone file. <c>Name</c> is absolute, lower case, no trailing dot.</summary>
public sealed record ZoneRecord(string Name, string Type, string Value);

/// <summary>
/// Reads the BIND-format zone text Stalwart returns in a domain's read-only <c>dnsZoneFile</c>
/// property, so the panel can show each record on its own row and check it.
///
/// <para>
/// Only the subset a generated zone uses is understood: <c>$ORIGIN</c>, owner names that are
/// absolute, relative or <c>@</c>, a blank owner meaning "the previous one", an optional TTL and
/// class in either order, comments, and records spread over several lines in parentheses. The last
/// matters: Stalwart writes a 2048-bit RSA DKIM key as several quoted strings across lines, and TXT
/// readers join those strings with nothing between them, so this does too. Anything it cannot read
/// is skipped rather than guessed at — the raw zone stays on the page for the customer to copy.
/// </para>
/// </summary>
public static class StalwartZoneParser
{
    private static readonly HashSet<string> Classes = new(StringComparer.OrdinalIgnoreCase) { "IN", "CH", "HS" };

    public static IReadOnlyList<ZoneRecord> Parse(string? zone, string origin)
    {
        if (string.IsNullOrWhiteSpace(zone)) return [];
        origin = Normalize(origin);
        var records = new List<ZoneRecord>();
        string? previousOwner = null;

        foreach (var (line, inheritsOwner) in LogicalLines(zone))
        {
            var tokens = Tokenize(line);
            if (tokens.Count == 0) continue;

            if (!tokens[0].Quoted && tokens[0].Text.StartsWith('$'))
            {
                if (tokens[0].Text.Equals("$ORIGIN", StringComparison.OrdinalIgnoreCase) && tokens.Count > 1)
                    origin = Resolve(tokens[1].Text, origin);
                continue;
            }

            var index = 0;
            string owner;
            if (inheritsOwner)
            {
                if (previousOwner is null) continue;
                owner = previousOwner;
            }
            else
            {
                owner = Resolve(tokens[0].Text, origin);
                index = 1;
            }

            // TTL and class may come in either order, each at most once.
            for (var skipped = 0; skipped < 2 && index < tokens.Count && !tokens[index].Quoted; skipped++)
            {
                var text = tokens[index].Text;
                if (IsTtl(text) || Classes.Contains(text)) index++;
                else break;
            }
            if (index >= tokens.Count || tokens[index].Quoted) continue;

            var type = tokens[index].Text.ToUpperInvariant();
            var data = tokens.Skip(index + 1).ToList();
            if (data.Count == 0) continue;

            var value = type == "TXT"
                ? string.Concat(data.Select(t => t.Text))
                : string.Join(' ', data.Select(t => t.Text));
            records.Add(new ZoneRecord(owner, type, value));
            previousOwner = owner;
        }
        return records;
    }

    /// <summary>The host part of an MX value ("10 mail.example.com.") or null.</summary>
    public static DnsMxValue? ParseMx(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var preference)) return null;
        return new DnsMxValue(preference, Normalize(parts[1]));
    }

    public sealed record DnsMxValue(int Preference, string Host);

    internal static string Normalize(string name) => name.Trim().TrimEnd('.').ToLowerInvariant();

    private static string Resolve(string name, string origin)
    {
        if (name == "@") return origin;
        if (name.EndsWith('.')) return Normalize(name);
        return Normalize(name + "." + origin);
    }

    private static bool IsTtl(string text) =>
        text.Length > 0 && char.IsDigit(text[0]) && text.All(c => char.IsDigit(c) || "smhdwSMHDW".Contains(c));

    /// <summary>Splits the text into records: comments removed, parenthesised continuations joined.</summary>
    private static IEnumerable<(string Line, bool InheritsOwner)> LogicalLines(string zone)
    {
        var current = new StringBuilder();
        var inheritsOwner = false;
        var atLineStart = true;
        var depth = 0;
        var inQuote = false;
        var inComment = false;

        for (var i = 0; i < zone.Length; i++)
        {
            var c = zone[i];
            if (c == '\r') continue;
            if (c == '\n')
            {
                inComment = false;
                if (depth == 0 && !inQuote)
                {
                    if (current.ToString().Trim().Length > 0) yield return (current.ToString(), inheritsOwner);
                    current.Clear();
                    atLineStart = true;
                    continue;
                }
                current.Append(' ');
                continue;
            }
            if (inComment) continue;

            if (atLineStart && current.Length == 0)
            {
                inheritsOwner = c is ' ' or '\t';
                atLineStart = false;
            }

            if (inQuote)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < zone.Length) current.Append(zone[++i]);
                else if (c == '"') inQuote = false;
                continue;
            }

            switch (c)
            {
                case '"': inQuote = true; current.Append(c); break;
                case ';': inComment = true; break;
                case '(': depth++; current.Append(' '); break;
                case ')': depth = Math.Max(0, depth - 1); current.Append(' '); break;
                default: current.Append(c); break;
            }
        }
        if (current.ToString().Trim().Length > 0) yield return (current.ToString(), inheritsOwner);
    }

    private readonly record struct Token(string Text, bool Quoted);

    private static List<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            if (line[i] == '"')
            {
                var text = new StringBuilder();
                i++;
                while (i < line.Length && line[i] != '"')
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        // \DDD is a decimal byte; anything else escapes itself.
                        if (i + 3 < line.Length && char.IsDigit(line[i + 1]) && char.IsDigit(line[i + 2]) && char.IsDigit(line[i + 3]))
                        {
                            text.Append((char)int.Parse(line.AsSpan(i + 1, 3)));
                            i += 4;
                            continue;
                        }
                        text.Append(line[i + 1]);
                        i += 2;
                        continue;
                    }
                    text.Append(line[i++]);
                }
                i++; // closing quote
                tokens.Add(new Token(text.ToString(), true));
                continue;
            }
            var start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '"') i++;
            tokens.Add(new Token(line[start..i], false));
        }
        return tokens;
    }
}
