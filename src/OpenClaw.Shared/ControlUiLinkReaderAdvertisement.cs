// Parses read-only link-reader capabilities advertised by the Gateway hello.
// Consumers must still check the current connection's method and operator scope before every RPC.
// Usage: var readers = ControlUiLinkReaderAdvertisement.Parse(helloPayload);
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared;

/// <summary>A bounded, passive plugin link-reader descriptor from the current Gateway hello.</summary>
public sealed record ControlUiLinkReaderDescriptor(
    string PluginId,
    string Id,
    string Label,
    string? Icon,
    IReadOnlyList<string> Hosts,
    string PathPattern,
    string DetailMethod,
    string? PreviewMethod,
    string? ImageMethod,
    bool SessionScoped,
    bool Progressive);

/// <summary>Validates optional Gateway-advertised plugin link readers without failing the handshake.</summary>
public static class ControlUiLinkReaderAdvertisement
{
    private const int MaximumDescriptors = 64;
    private static readonly TimeSpan PathPatternTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly IReadOnlyDictionary<string, string> GeneralCategoryAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["C"] = "C", ["Other"] = "C",
            ["Cc"] = "Cc", ["Control"] = "Cc",
            ["Cf"] = "Cf", ["Format"] = "Cf",
            ["Cn"] = "Cn", ["Unassigned"] = "Cn",
            ["Co"] = "Co", ["Private_Use"] = "Co",
            ["Cs"] = "Cs", ["Surrogate"] = "Cs",
            ["L"] = "L", ["Letter"] = "L",
            ["Ll"] = "Ll", ["Lowercase_Letter"] = "Ll",
            ["Lm"] = "Lm", ["Modifier_Letter"] = "Lm",
            ["Lo"] = "Lo", ["Other_Letter"] = "Lo",
            ["Lt"] = "Lt", ["Titlecase_Letter"] = "Lt",
            ["Lu"] = "Lu", ["Uppercase_Letter"] = "Lu",
            ["M"] = "M", ["Mark"] = "M",
            ["Mc"] = "Mc", ["Spacing_Mark"] = "Mc",
            ["Me"] = "Me", ["Enclosing_Mark"] = "Me",
            ["Mn"] = "Mn", ["Nonspacing_Mark"] = "Mn",
            ["N"] = "N", ["Number"] = "N",
            ["Nd"] = "Nd", ["Decimal_Number"] = "Nd",
            ["Nl"] = "Nl", ["Letter_Number"] = "Nl",
            ["No"] = "No", ["Other_Number"] = "No",
            ["P"] = "P", ["Punctuation"] = "P",
            ["Pc"] = "Pc", ["Connector_Punctuation"] = "Pc",
            ["Pd"] = "Pd", ["Dash_Punctuation"] = "Pd",
            ["Pe"] = "Pe", ["Close_Punctuation"] = "Pe",
            ["Pf"] = "Pf", ["Final_Punctuation"] = "Pf",
            ["Pi"] = "Pi", ["Initial_Punctuation"] = "Pi",
            ["Po"] = "Po", ["Other_Punctuation"] = "Po",
            ["Ps"] = "Ps", ["Open_Punctuation"] = "Ps",
            ["S"] = "S", ["Symbol"] = "S",
            ["Sc"] = "Sc", ["Currency_Symbol"] = "Sc",
            ["Sk"] = "Sk", ["Modifier_Symbol"] = "Sk",
            ["Sm"] = "Sm", ["Math_Symbol"] = "Sm",
            ["So"] = "So", ["Other_Symbol"] = "So",
            ["Z"] = "Z", ["Separator"] = "Z",
            ["Zl"] = "Zl", ["Line_Separator"] = "Zl",
            ["Zp"] = "Zp", ["Paragraph_Separator"] = "Zp",
            ["Zs"] = "Zs", ["Space_Separator"] = "Zs",
        };

    /// <summary>Returns only bounded descriptors whose host and anchored path pattern are valid.</summary>
    public static IReadOnlyList<ControlUiLinkReaderDescriptor> Parse(JsonElement hello)
    {
        if (hello.ValueKind != JsonValueKind.Object ||
            !hello.TryGetProperty("controlUiLinkReaders", out var readers) ||
            readers.ValueKind != JsonValueKind.Array)
            return Array.Empty<ControlUiLinkReaderDescriptor>();

        var parsed = new List<ControlUiLinkReaderDescriptor>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reader in readers.EnumerateArray().Take(MaximumDescriptors))
        {
            if (!TryParse(reader, out var descriptor) ||
                !identities.Add($"{descriptor.PluginId}:{descriptor.Id}"))
                continue;
            parsed.Add(descriptor);
        }
        return parsed.AsReadOnly();
    }

    private static bool TryParse(JsonElement value, out ControlUiLinkReaderDescriptor descriptor)
    {
        descriptor = null!;
        if (value.ValueKind != JsonValueKind.Object ||
            !ReadBoundedString(value, "pluginId", 128, out var pluginId) ||
            !ReadBoundedString(value, "id", 128, out var id) ||
            !ReadBoundedString(value, "label", 256, out var label) ||
            !value.TryGetProperty("linkReader", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("hosts", out var hostsValue) ||
            hostsValue.ValueKind != JsonValueKind.Array ||
            hostsValue.GetArrayLength() is < 1 or > 16 ||
            !ReadBoundedString(metadata, "pathPattern", 1024, out var pathPattern) ||
            !IsAnchoredPattern(pathPattern) ||
            !ReadBoundedString(metadata, "detailMethod", 128, out var detailMethod))
            return false;

        var hosts = new List<string>();
        foreach (var hostValue in hostsValue.EnumerateArray())
        {
            if (hostValue.ValueKind != JsonValueKind.String ||
                !IsExactLowercaseDnsHost(hostValue.GetString()))
                return false;
            var host = hostValue.GetString()!;
            if (!hosts.Contains(host, StringComparer.Ordinal))
                hosts.Add(host);
        }
        if (hosts.Count == 0)
            return false;

        var previewMethod = OptionalBoundedString(metadata, "previewMethod", 128);
        var imageMethod = OptionalBoundedString(metadata, "imageMethod", 128);
        if (IsInvalidOptionalString(metadata, "previewMethod", 128) ||
            IsInvalidOptionalString(metadata, "imageMethod", 128) ||
            !OptionalBoolean(metadata, "sessionScoped", out var sessionScoped) ||
            !OptionalBoolean(metadata, "progressive", out var progressive))
            return false;
        var icon = OptionalBoundedString(value, "icon", 128);

        descriptor = new ControlUiLinkReaderDescriptor(pluginId, id, label, icon,
            hosts.AsReadOnly(), pathPattern, detailMethod, previewMethod, imageMethod,
            sessionScoped, progressive);
        return true;
    }

    private static bool ReadBoundedString(JsonElement value, string property, int maximumLength, out string text)
    {
        text = string.Empty;
        if (!value.TryGetProperty(property, out var element) ||
            element.ValueKind != JsonValueKind.String)
            return false;
        var candidate = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(candidate) || candidate.Length > maximumLength)
            return false;
        text = candidate;
        return true;
    }

    private static string? OptionalBoundedString(JsonElement value, string property, int maximumLength)
    {
        if (!value.TryGetProperty(property, out var element))
            return null;
        if (element.ValueKind != JsonValueKind.String)
            return null;
        var candidate = element.GetString()?.Trim();
        return !string.IsNullOrEmpty(candidate) && candidate.Length <= maximumLength
            ? candidate
            : null;
    }

    private static bool IsInvalidOptionalString(JsonElement value, string property, int maximumLength)
    {
        if (!value.TryGetProperty(property, out var element))
            return false;
        if (element.ValueKind != JsonValueKind.String)
            return true;
        var candidate = element.GetString()?.Trim();
        return string.IsNullOrEmpty(candidate) || candidate.Length > maximumLength;
    }

    private static bool OptionalBoolean(JsonElement value, string property, out bool result)
    {
        result = false;
        if (!value.TryGetProperty(property, out var element))
            return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        result = element.GetBoolean();
        return true;
    }

    private static bool IsExactLowercaseDnsHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        host.Length <= 253 &&
        host.All(character => character <= 0x7F) &&
        host == host.ToLowerInvariant() &&
        !host.EndsWith(".", StringComparison.Ordinal) &&
        Uri.CheckHostName(host) == UriHostNameType.Dns &&
        !host.Contains('*');

    private static bool IsAnchoredPattern(string pattern)
    {
        if (pattern.Length is < 2 or > 1024 || pattern[0] != '^' || pattern[^1] != '$')
            return false;
        return TryCreatePathPatternRegex(pattern) is not null;
    }

    /// <summary>
    /// Matches a bounded URL path pattern with JavaScript Unicode code-point,
    /// general-category, ASCII, and Latin-script escapes. Invalid patterns and match timeouts fail closed.
    /// </summary>
    public static bool IsPathPatternMatch(string path, string pattern)
    {
        if (path.Length > 8192 || pattern.Length > 1024)
            return false;
        var regex = TryCreatePathPatternRegex(pattern);
        if (regex is null)
            return false;
        try
        {
            return regex.IsMatch(path);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static Regex? TryCreatePathPatternRegex(string pattern)
    {
        if (!TryNormalizeJavaScriptUnicode(pattern, out var normalized))
            return null;
        try
        {
            return new Regex(
                normalized,
                RegexOptions.CultureInvariant | RegexOptions.ECMAScript,
                PathPatternTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool TryNormalizeJavaScriptUnicode(string pattern, out string normalized)
    {
        var builder = new StringBuilder(pattern.Length);
        var inCharacterClass = false;
        var characterClassStart = -1;
        for (var index = 0; index < pattern.Length; index++)
        {
            var current = pattern[index];
            if (current != '\\')
            {
                if (current == '[' && inCharacterClass)
                {
                    builder.Append(@"\x5B");
                    continue;
                }

                if (char.IsHighSurrogate(current) &&
                    index + 1 < pattern.Length &&
                    char.IsLowSurrogate(pattern[index + 1]))
                {
                    var codePoint = char.ConvertToUtf32(current, pattern[index + 1]);
                    if (inCharacterClass &&
                        IsDescendingAstralRange(
                            pattern, characterClassStart, index, index + 1, codePoint))
                    {
                        normalized = string.Empty;
                        return false;
                    }

                    AppendCodePoint(builder, codePoint, inCharacterClass);
                    index++;
                    continue;
                }

                if (current == '[' && !inCharacterClass)
                {
                    inCharacterClass = true;
                    characterClassStart = index;
                }
                else if (current == ']')
                {
                    if (!inCharacterClass)
                    {
                        normalized = string.Empty;
                        return false;
                    }

                    var firstContentIndex = characterClassStart + 1;
                    if (firstContentIndex < index && pattern[firstContentIndex] == '^')
                        firstContentIndex++;
                    if (firstContentIndex == index)
                    {
                        normalized = string.Empty;
                        return false;
                    }

                    inCharacterClass = false;
                    characterClassStart = -1;
                }

                builder.Append(current);
                continue;
            }

            if (index + 1 >= pattern.Length)
            {
                normalized = string.Empty;
                return false;
            }

            var escape = pattern[index + 1];
            if (inCharacterClass && escape == '-')
            {
                builder.Append(@"\x2D");
                index++;
                continue;
            }

            if (escape == 'u' && index + 2 < pattern.Length && pattern[index + 2] == '{')
            {
                var end = pattern.IndexOf('}', index + 3);
                if (end < 0 || !TryParseCodePoint(pattern.AsSpan(index + 3, end - index - 3), out var codePoint))
                {
                    normalized = string.Empty;
                    return false;
                }

                if (inCharacterClass &&
                    IsDescendingAstralRange(pattern, characterClassStart, index, end, codePoint))
                {
                    normalized = string.Empty;
                    return false;
                }

                AppendCodePoint(builder, codePoint, inCharacterClass);
                index = end;
                continue;
            }

            if (TryReadEscapedSurrogatePair(
                    pattern, index, out var pairEnd, out var pairedCodePoint))
            {
                if (inCharacterClass &&
                    IsDescendingAstralRange(
                        pattern, characterClassStart, index, pairEnd, pairedCodePoint))
                {
                    normalized = string.Empty;
                    return false;
                }

                AppendCodePoint(builder, pairedCodePoint, inCharacterClass);
                index = pairEnd;
                continue;
            }

            if (escape is 'p' or 'P' && index + 2 < pattern.Length && pattern[index + 2] == '{')
            {
                var end = pattern.IndexOf('}', index + 3);
                if (end < 0 ||
                    (inCharacterClass &&
                     IsCharacterClassRangeEndpoint(
                         pattern, characterClassStart, index, end, out _)) ||
                    !TryTranslateUnicodeProperty(
                        pattern.AsSpan(index + 3, end - index - 3),
                        escape,
                        inCharacterClass,
                        out var translated))
                {
                    normalized = string.Empty;
                    return false;
                }

                builder.Append(translated);
                index = end;
                continue;
            }

            builder.Append(current).Append(escape);
            index++;
        }

        if (inCharacterClass)
        {
            normalized = string.Empty;
            return false;
        }

        normalized = builder.ToString();
        return true;
    }

    private static bool IsCharacterClassRangeEndpoint(
        string pattern,
        int characterClassStart,
        int atomStart,
        int atomEnd,
        out bool isRangeStart)
    {
        var firstContentIndex = characterClassStart + 1;
        if (firstContentIndex < pattern.Length && pattern[firstContentIndex] == '^')
            firstContentIndex++;

        var index = firstContentIndex;
        var rangeEndpointPending = false;
        var previousAtomIsRangeEnd = false;
        while (index < atomStart)
        {
            if (char.IsHighSurrogate(pattern[index]) &&
                index + 1 < atomStart &&
                char.IsLowSurrogate(pattern[index + 1]))
            {
                previousAtomIsRangeEnd = rangeEndpointPending;
                rangeEndpointPending = false;
                index += 2;
                continue;
            }

            if (pattern[index] == '\\')
            {
                if (TryReadEscapedSurrogatePair(pattern, index, out var pairEnd, out _))
                {
                    previousAtomIsRangeEnd = rangeEndpointPending;
                    rangeEndpointPending = false;
                    index = pairEnd + 1;
                    continue;
                }

                var escapeEnd = GetCharacterClassEscapeEnd(pattern, index);
                previousAtomIsRangeEnd = rangeEndpointPending;
                rangeEndpointPending = false;
                index = escapeEnd + 1;
                continue;
            }

            if (pattern[index] == '-')
            {
                if (rangeEndpointPending)
                {
                    rangeEndpointPending = false;
                    previousAtomIsRangeEnd = true;
                    index++;
                    continue;
                }

                var hasLeftAtom = index > firstContentIndex;
                var hasRightAtom = index + 1 < pattern.Length && pattern[index + 1] != ']';
                rangeEndpointPending = hasLeftAtom && hasRightAtom && !previousAtomIsRangeEnd;
                previousAtomIsRangeEnd = false;
                index++;
                continue;
            }

            previousAtomIsRangeEnd = rangeEndpointPending;
            rangeEndpointPending = false;
            index++;
        }

        var isRangeEnd = rangeEndpointPending;
        var next = atomEnd + 1;
        isRangeStart = !isRangeEnd &&
            next + 1 < pattern.Length &&
            pattern[next] == '-' &&
            pattern[next + 1] != ']';
        return isRangeEnd || isRangeStart;
    }

    private static bool IsDescendingAstralRange(
        string pattern,
        int characterClassStart,
        int atomStart,
        int atomEnd,
        int codePoint)
    {
        if (codePoint <= 0xFFFF ||
            !IsCharacterClassRangeEndpoint(
                pattern, characterClassStart, atomStart, atomEnd, out var isRangeStart) ||
            !isRangeStart)
            return false;

        return !TryReadCharacterClassCodePoint(pattern, atomEnd + 2, out var rangeEnd) ||
            codePoint > rangeEnd;
    }

    private static bool TryReadCharacterClassCodePoint(string pattern, int index, out int codePoint)
    {
        codePoint = 0;
        if (index >= pattern.Length || pattern[index] == ']')
            return false;

        if (pattern[index] != '\\')
        {
            var current = pattern[index];
            codePoint = char.IsHighSurrogate(current) &&
                index + 1 < pattern.Length &&
                char.IsLowSurrogate(pattern[index + 1])
                    ? char.ConvertToUtf32(current, pattern[index + 1])
                    : current;
            return true;
        }

        if (index + 1 >= pattern.Length)
            return false;

        var escape = pattern[index + 1];
        if (escape == 'u')
        {
            if (index + 2 < pattern.Length && pattern[index + 2] == '{')
            {
                var end = pattern.IndexOf('}', index + 3);
                return end >= 0 &&
                    TryParseCodePoint(pattern.AsSpan(index + 3, end - index - 3), out codePoint);
            }

            if (index + 5 >= pattern.Length ||
                !int.TryParse(
                    pattern.AsSpan(index + 2, 4),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var codeUnit))
                return false;

            if (char.IsHighSurrogate((char)codeUnit) &&
                TryReadEscapedSurrogatePair(pattern, index, out _, out codePoint))
                return true;

            codePoint = codeUnit;
            return true;
        }

        if (escape == 'x')
        {
            return index + 3 < pattern.Length &&
                int.TryParse(
                    pattern.AsSpan(index + 2, 2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out codePoint);
        }

        if (escape == 'c' && index + 2 < pattern.Length && char.IsAsciiLetter(pattern[index + 2]))
        {
            codePoint = char.ToUpperInvariant(pattern[index + 2]) % 32;
            return true;
        }

        codePoint = escape switch
        {
            'b' => '\b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            '0' when index + 2 >= pattern.Length || !char.IsAsciiDigit(pattern[index + 2]) => '\0',
            '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or
                '{' or '}' or '|' or '/' or '-' => escape,
            _ => -1,
        };
        return codePoint >= 0;
    }

    private static bool TryReadEscapedSurrogatePair(
        string pattern,
        int index,
        out int pairEnd,
        out int codePoint)
    {
        pairEnd = index;
        codePoint = 0;
        if (index + 11 >= pattern.Length ||
            pattern[index] != '\\' ||
            pattern[index + 1] != 'u' ||
            pattern[index + 6] != '\\' ||
            pattern[index + 7] != 'u' ||
            !int.TryParse(
                pattern.AsSpan(index + 2, 4),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var highSurrogate) ||
            !int.TryParse(
                pattern.AsSpan(index + 8, 4),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var lowSurrogate) ||
            !char.IsHighSurrogate((char)highSurrogate) ||
            !char.IsLowSurrogate((char)lowSurrogate))
            return false;

        pairEnd = index + 11;
        codePoint = char.ConvertToUtf32((char)highSurrogate, (char)lowSurrogate);
        return true;
    }

    private static int GetCharacterClassEscapeEnd(string pattern, int index)
    {
        var escaped = pattern[index + 1];
        if ((escaped is 'p' or 'P' or 'u') &&
            index + 2 < pattern.Length &&
            pattern[index + 2] == '{')
        {
            var end = pattern.IndexOf('}', index + 3);
            if (end >= 0)
                return end;
        }

        if (escaped == 'x' && index + 3 < pattern.Length)
            return index + 3;
        if (escaped == 'u' && index + 5 < pattern.Length)
            return index + 5;
        if (escaped == 'c' && index + 2 < pattern.Length)
            return index + 2;
        return index + 1;
    }

    private static bool TryTranslateUnicodeProperty(
        ReadOnlySpan<char> property,
        char escape,
        bool inCharacterClass,
        out string translated)
    {
        if (property.SequenceEqual("ASCII"))
        {
            translated = escape == 'p' ? @"\p{IsBasicLatin}" : @"\P{IsBasicLatin}";
            return true;
        }

        if (property.SequenceEqual("Script=Latin"))
        {
            // URI path matching sees non-ASCII characters percent-encoded, so Latin script is A-Z/a-z.
            translated = escape == 'p'
                ? inCharacterClass ? "A-Za-z" : "[A-Za-z]"
                : inCharacterClass ? @"\x00-\x40\x5B-\x60\x7B-\x7F" : "[^A-Za-z]";
            return true;
        }

        if (TryTranslateGeneralCategory(property, out var category))
        {
            translated = $"\\{escape}{{{category}}}";
            return true;
        }

        translated = string.Empty;
        return false;
    }

    private static bool TryParseCodePoint(ReadOnlySpan<char> hexadecimal, out int codePoint)
    {
        codePoint = 0;
        var firstNonZero = 0;
        while (firstNonZero < hexadecimal.Length && hexadecimal[firstNonZero] == '0')
            firstNonZero++;
        var trimmed = hexadecimal[firstNonZero..];
        if (trimmed.IsEmpty)
            return hexadecimal.Length > 0;

        return trimmed.Length <= 6 &&
            int.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out codePoint) &&
            codePoint <= 0x10FFFF;
    }

    private static void AppendCodePoint(StringBuilder builder, int codePoint, bool inCharacterClass)
    {
        if (codePoint <= 0xFFFF)
        {
            builder.Append("\\u").Append(codePoint.ToString("X4", CultureInfo.InvariantCulture));
            return;
        }

        if (inCharacterClass)
        {
            // URI path strings are percent-encoded, so this sentinel cannot match one.
            builder.Append("\\uFFFF");
            return;
        }

        var scalar = codePoint - 0x10000;
        builder.Append("(?:\\u")
            .Append((0xD800 + (scalar >> 10)).ToString("X4", CultureInfo.InvariantCulture))
            .Append("\\u")
            .Append((0xDC00 + (scalar & 0x3FF)).ToString("X4", CultureInfo.InvariantCulture))
            .Append(')');
    }

    private static bool TryTranslateGeneralCategory(ReadOnlySpan<char> property, out string category)
    {
        var name = property;
        var separator = property.IndexOf('=');
        if (separator >= 0)
        {
            var key = property[..separator];
            if (!key.SequenceEqual("General_Category") && !key.SequenceEqual("gc"))
            {
                category = string.Empty;
                return false;
            }
            name = property[(separator + 1)..];
        }

        if (GeneralCategoryAliases.TryGetValue(name.ToString(), out category!))
            return true;
        category = string.Empty;
        return false;
    }

}
