using System.Collections;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DebugBundle.Redaction;

/// <summary>Mandatory bounded protection for application-owned telemetry fields.</summary>
public static partial class TelemetryPrivacy
{
    private const string Redacted = "[REDACTED]";
    private const int MaxBytes = 256 * 1024;
    private const int MaxCustomKeys = 128;
    private const int MaxCustomKeyLength = 64;
    private static readonly HashSet<string> EmptyExactKeys = new(StringComparer.Ordinal);
    private static readonly string[] Fields =
    {
        "password", "secret", "token", "api_key", "apikey", "access_token", "refresh_token",
        "private_key", "reference_key", "authorization", "bearer", "cookie", "session_id",
        "passwd", "passphrase", "pwd", "credential", "credentials", "basic_auth", "jwt",
        "csrf", "xsrf", "signing_key", "encryption_key", "master_key", "ssh_key", "pem",
        "keystore", "keychain", "recovery_code", "backup_code", "ssn", "credit_card",
        "card_number", "cvv", "cvc", "pin", "expiry", "phone", "telephone", "otp",
        "verification_code", "iban", "routing_number", "account_number", "bank_account",
        "passport", "drivers_license", "connection_string", "database_url", "dsn",
        "redis_url", "mongo_uri", "client_secret", "x_api_key", "set_cookie",
        "proxy_authorization"
    };
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex AcronymBoundary = new("([A-Z]+)([A-Z][a-z])", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex CamelBoundary = new("([a-z0-9])([A-Z])", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex NonAlnum = new("[^a-z0-9]+", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex PemPattern = new(
        "-----BEGIN (?:RSA |EC |DSA |OPENSSH |ENCRYPTED |PGP )?PRIVATE KEY(?: BLOCK)?-----[\\s\\S]*?-----END (?:RSA |EC |DSA |OPENSSH |ENCRYPTED |PGP )?PRIVATE KEY(?: BLOCK)?-----",
        IgnoreCase, MatchTimeout);
    private static readonly Regex PemStartPattern = new(
        "-----BEGIN (?:RSA |EC |DSA |OPENSSH |ENCRYPTED |PGP )?PRIVATE KEY(?: BLOCK)?-----",
        IgnoreCase, MatchTimeout);
    private static readonly Regex HeaderPattern = new("\\b(Authorization|Proxy-Authorization|Cookie|Set-Cookie)\\s*:\\s*[^\\r\\n]*", IgnoreCase, MatchTimeout);
    private static readonly Regex BearerPattern = new("\\b(Bearer|Basic)\\s+[A-Za-z0-9._~+/-]{4,}={0,2}(?![A-Za-z0-9._~+/=-])", IgnoreCase, MatchTimeout);
    private static readonly Regex DebugBundleTokenPattern = new(
        "\\bdbundle_(?:proj|mem|sec|probe|agent|invite|org_invite|org_transfer|whsec|asec)_[A-Za-z0-9_-]+\\b",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ProviderTokenPattern = new(
        "\\b(?:"
        + "eyJ[A-Za-z0-9_-]{10,}\\.eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]{10,}"
        + "|(?:AKIA|ASIA)[0-9A-Z]{16}"
        + "|(?:sk|rk)_(?:live|test)_[0-9A-Za-z]{16,}|whsec_[0-9A-Za-z]{16,}"
        + "|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,}"
        + "|sk-(?:proj-|ant-)[A-Za-z0-9_-]{20,}"
        + "|AIza[0-9A-Za-z_-]{35}"
        + "|xox[bpears]-[0-9A-Za-z-]{10,}"
        + "|SG\\.[A-Za-z0-9_-]{22}\\.[A-Za-z0-9_-]{43}"
        + "|sbp_[a-f0-9]{40}"
        + "|re_[A-Za-z0-9_]{20,}"
        + "|npm_[A-Za-z0-9]{36}|pypi-[A-Za-z0-9_-]{20,}"
        + ")\\b",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SsnPattern = new(
        "(?<![A-Za-z0-9_-])(?!000|666|9\\d{2})\\d{3}-(?!00)\\d{2}-(?!0000)\\d{4}(?![A-Za-z0-9_-])",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex UrlPattern = new(
        "\\b(?:https?|postgres(?:ql)?|mysql|mariadb|mongodb(?:\\+srv)?|rediss?|amqps?|s?ftp|wss?)://[^\\s<>\"']+",
        IgnoreCase, MatchTimeout);
    private static readonly Regex CardPattern = new(
        "(?<![A-Za-z0-9_-])(?:[0-9][ -]?){12,18}[0-9](?![A-Za-z0-9_-])",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex PercentEncodedAssignmentPattern = new(
        "(?<![A-Za-z0-9_.-])([A-Za-z0-9_.-]{1,128})%3([adAD])((?:%[0-9A-Fa-f]{2}|[^\\s&,;])+)",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex GenericAssignmentPattern = new(
        "(?<![A-Za-z0-9_.-])([A-Za-z0-9_.-]{1,128})([\"']?\\s*[:=]\\s*)(\"(?:\\\\.|[^\"])*\"|'(?:\\\\.|[^'])*'|[^\\s&,;]+)",
        RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex MalformedLabelPattern = new(
        "(?:password|token|secret|authorization|cookie|api_key|apikey)[\"']?\\s*[:=]",
        IgnoreCase, MatchTimeout);
    private static readonly HashSet<string> DefaultCanonicalKeys = new(Fields.Select(Canonical), StringComparer.Ordinal);

    public static object? Protect(object? value, IEnumerable<string>? additionalFields = null)
        => Protect(value, additionalFields, exactFields: null);

    public static object? Protect(object? value, IEnumerable<string>? additionalFields, IEnumerable<string>? exactFields)
    {
        var extra = additionalFields?.Take(MaxCustomKeys + 1).ToArray() ?? Array.Empty<string>();
        var exact = exactFields?.Take(MaxCustomKeys + 1).ToArray() ?? Array.Empty<string>();
        if (extra.Length + exact.Length > MaxCustomKeys ||
            extra.Any(field => string.IsNullOrWhiteSpace(field) || field.Length > MaxCustomKeyLength) ||
            exact.Any(field => string.IsNullOrWhiteSpace(field) || field.Length > MaxCustomKeyLength))
        {
            throw new ArgumentException("unsafe_input");
        }

        var work = new Work(extra, exact);
        var result = Visit(value, work, 0, true);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result)) > MaxBytes)
        {
            throw new ArgumentException("budget_exceeded");
        }
        return result;
    }

    private sealed class Work
    {
        public int Nodes;
        public int Bytes;
        public readonly HashSet<object> Seen = new(ReferenceComparer.Instance);
        public readonly HashSet<string> Keys;
        public readonly HashSet<string> ExactKeys;

        public Work(string[] extra, string[] exact)
        {
            Keys = extra.Length == 0
                ? DefaultCanonicalKeys
                : new HashSet<string>(DefaultCanonicalKeys.Concat(extra.Select(Canonical)), StringComparer.Ordinal);
            ExactKeys = exact.Length == 0
                ? EmptyExactKeys
                : new HashSet<string>(exact.Select(field => AsciiLower(field.Trim())), StringComparer.Ordinal);
        }
    }

    internal static string AsciiLower(string value)
    {
        var changed = false;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is >= 'A' and <= 'Z')
            {
                changed = true;
                break;
            }
        }
        if (!changed) return value;
        var chars = value.ToCharArray();
        for (var index = 0; index < chars.Length; index++)
        {
            if (chars[index] is >= 'A' and <= 'Z')
            {
                chars[index] = (char)(chars[index] + ('a' - 'A'));
            }
        }
        return new string(chars);
    }

    private static bool ExactSensitiveKey(string key, Work work)
        => work.ExactKeys.Count > 0 && work.ExactKeys.Contains(AsciiLower(key.Trim()));

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();
        public new bool Equals(object? left, object? right) => ReferenceEquals(left, right);
        public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
    }

    private static string Canonical(string value) => NonAlnum.Replace(value.ToLowerInvariant(), string.Empty);

    private static bool SensitiveKey(string key, Work work)
    {
        var normalized = AcronymBoundary.Replace(key.Trim(), "$1_$2");
        normalized = CamelBoundary.Replace(normalized, "$1_$2").ToLowerInvariant();
        var segments = NonAlnum.Split(normalized);
        for (var start = 0; start < segments.Length; start++)
        {
            if (segments[start].Length == 0) continue;
            var combined = new StringBuilder();
            for (var end = start; end < segments.Length; end++)
            {
                if (segments[end].Length == 0) continue;
                combined.Append(segments[end]);
                if (work.Keys.Contains(combined.ToString())) return true;
            }
        }
        return false;
    }

    private static void Count(Work work, string text)
    {
        work.Bytes += Encoding.UTF8.GetByteCount(text);
        if (work.Bytes > MaxBytes) throw new ArgumentException("budget_exceeded");
    }

    // Exact framework containers cannot override Count, enumeration, or index access.
    // Wrappers around arbitrary application collections are intentionally unsupported.
    internal static bool IsSafeContainer(object value)
    {
        var type = value.GetType();
        if (type.IsArray) return type.GetArrayRank() == 1;
        if (type == typeof(Hashtable) || type == typeof(ArrayList)) return true;
        if (!type.IsGenericType) return false;
        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(List<>) ||
            (definition == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(string));
    }

    private static object? Visit(object? value, Work work, int depth, bool structured)
    {
        if (++work.Nodes > 4096) throw new ArgumentException("budget_exceeded");
        if (depth > 16) return Redacted;
        if (value is JsonElement element) return VisitJson(element, work, depth, structured);
        if (value is string text) return CleanString(text, work, structured);
        if (value is IDictionary dictionary && IsSafeContainer(value))
        {
            if (!work.Seen.Add(dictionary)) return "[Circular]";
            try
            {
                if (dictionary.Count > 256) return Redacted;
                var output = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key is not string key) throw new ArgumentException("unsafe_input");
                    if (key.Length > 128) continue;
                    Count(work, key);
                    if (ScrubText(key, work) != key) continue;
                    output[key] = SensitiveKey(key, work) || ExactSensitiveKey(key, work) ? Redacted : Visit(entry.Value, work, depth + 1, structured);
                }
                return output;
            }
            finally { work.Seen.Remove(dictionary); }
        }
        if (value is IEnumerable enumerable && IsSafeContainer(value))
        {
            if (!work.Seen.Add(enumerable)) return "[Circular]";
            try
            {
                var output = new List<object?>();
                foreach (var item in enumerable)
                {
                    if (output.Count >= 256) return Redacted;
                    output.Add(Visit(item, work, depth + 1, structured));
                }
                return output;
            }
            finally { work.Seen.Remove(enumerable); }
        }
        if (value is null or bool or byte or sbyte or short or ushort or int or uint or long or ulong or decimal) return value;
        if (value is double number && !double.IsNaN(number) && !double.IsInfinity(number)) return value;
        if (value is float fraction && !float.IsNaN(fraction) && !float.IsInfinity(fraction)) return value;
        if (value is char or DateTime or DateTimeOffset or Guid or TimeSpan or Enum) return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        return "[Unsupported value]";
    }

    private static object? VisitJson(JsonElement element, Work work, int depth, bool structured)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>();
                foreach (var property in element.EnumerateObject())
                {
                    if (map.Count >= 256) return Redacted;
                    map[property.Name] = property.Value;
                }
                return Visit(map, work, depth, structured);
            case JsonValueKind.Array:
                if (element.GetArrayLength() > 256) return Redacted;
                return Visit(element.EnumerateArray().ToArray(), work, depth, structured);
            case JsonValueKind.String: return Visit(element.GetString(), work, depth, structured);
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer)) return integer >= int.MinValue && integer <= int.MaxValue ? (object)(int)integer : integer;
                return element.GetDouble();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return null;
            default: throw new ArgumentException("unsafe_input");
        }
    }

    private static object CleanString(string text, Work work, bool structured)
    {
        if (text.Length > 16 * 1024 || Encoding.UTF8.GetByteCount(text) > 16 * 1024) return Redacted;
        Count(work, text);
        if (structured && (text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal)))
        {
            try
            {
                using var parsed = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 17 });
                if (parsed.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    return JsonSerializer.Serialize(VisitJson(parsed.RootElement, work, 0, false));
                }
            }
            catch (JsonException) { }
        }
        var cleaned = ScrubText(text, work);
        if (cleaned == text && (text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal)) &&
            MalformedLabelPattern.IsMatch(text))
        {
            return Redacted;
        }
        return cleaned;
    }

    private static string ScrubText(string text, Work work, bool scanUrls = true)
    {
        if (PemStartPattern.IsMatch(text) && !PemPattern.IsMatch(text)) return Redacted;
        var output = text;
        if (output.IndexOf('%') >= 0)
        {
            output = PercentEncodedAssignmentPattern.Replace(output, match =>
            {
                var lhs = match.Groups[1].Value;
                if (!SensitiveKey(lhs, work) && !ExactSensitiveKey(lhs, work)) return match.Value;
                var sep = string.Equals(match.Groups[2].Value, "a", StringComparison.OrdinalIgnoreCase) ? ":" : "=";
                return lhs + sep + Redacted;
            });
        }
        if (scanUrls && output.IndexOf("://", StringComparison.Ordinal) >= 0)
        {
            output = UrlPattern.Replace(output, match =>
            {
                var raw = match.Value.TrimEnd(')', '.', ',', ';');
                return ScrubUrl(raw, work) + match.Value.Substring(raw.Length);
            });
        }
        output = PemPattern.Replace(output, Redacted);
        output = HeaderPattern.Replace(output, "$1: [REDACTED]");
        output = BearerPattern.Replace(output, "$1 [REDACTED]");
        output = DebugBundleTokenPattern.Replace(output, Redacted);
        output = ProviderTokenPattern.Replace(output, Redacted);
        output = SsnPattern.Replace(output, Redacted);
        output = ScrubGenericAssignments(output, work);
        return CardPattern.Replace(output, match => ValidCard(match.Value) ? Redacted : match.Value);
    }

    private static string ScrubGenericAssignments(string text, Work work)
    {
        if (text.IndexOf('=') < 0 && text.IndexOf(':') < 0) return text;
        var offset = 0;
        var lastWritten = 0;
        StringBuilder? output = null;
        while (offset < text.Length)
        {
            var match = GenericAssignmentPattern.Match(text, offset);
            if (!match.Success) break;
            var lhs = match.Groups[1].Value;
            var sep = match.Groups[2];
            var rawVal = match.Groups[3].Value;
            var alreadyRedacted = rawVal is Redacted or "\"[REDACTED]\"" or "'[REDACTED]'" or "%5BREDACTED%5D";
            if (!alreadyRedacted && (SensitiveKey(lhs, work) || ExactSensitiveKey(lhs, work)))
            {
                output ??= new StringBuilder(text.Length);
                output.Append(text, lastWritten, match.Index - lastWritten);
                output.Append(lhs).Append(sep.Value).Append(Redacted);
                lastWritten = match.Index + match.Length;
                offset = lastWritten;
            }
            else
            {
                offset = sep.Index + sep.Length;
            }
        }
        if (output is null) return text;
        output.Append(text, lastWritten, text.Length - lastWritten);
        return output.ToString();
    }

    private static bool ValidCard(string value)
    {
        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19 || digits.All(ch => ch == digits[0])) return false;
        var sum = 0;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            if ((digits.Length - index) % 2 == 0) { digit *= 2; if (digit > 9) digit -= 9; }
            sum += digit;
        }
        return sum % 10 == 0;
    }

    private static string ScrubUrl(string raw, Work work)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return Redacted;
        var output = new StringBuilder(uri.Scheme).Append("://");
        if (uri.UserInfo.Length > 0) output.Append("REDACTED@");
        output.Append(uri.Host);
        if (!uri.IsDefaultPort && uri.Port > 0) output.Append(':').Append(uri.Port);
        output.Append(uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath);
        if (uri.Query.Length > 1)
        {
            var pairs = new List<string>();
            foreach (var pair in uri.Query.Substring(1).Split('&'))
            {
                var parts = pair.Split(new[] { '=' }, 2);
                string key;
                string value;
                try
                {
                    key = Uri.UnescapeDataString(parts[0]);
                    value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
                }
                catch (UriFormatException)
                {
                    return Redacted;
                }
                if (key.Length > 128 || ScrubText(key, work, false) != key) continue;
                var scrubbedValue = SensitiveKey(key, work) || ExactSensitiveKey(key, work) || ScrubText(value, work, false) != value
                    ? Redacted
                    : value;
                pairs.Add(Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(scrubbedValue));
            }
            if (pairs.Count > 0)
            {
                output.Append('?').Append(string.Join("&", pairs));
            }
        }
        return output.ToString();
    }
}
