using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Core.Diagnostics;

public sealed record PrivacyContext(string UserName = "", string MachineName = "", string UserProfile = "");

public sealed class PrivacyRedactor
{
    internal const string Mask = "<REDACTED>";
    const int MaximumTextLength = 2 * 1024 * 1024;
    const string CredentialName =
        """(?:[A-Z0-9]+[_-])*(?:auth(?:entication|orization)?[_ -]?(?:token|key)|access[_ -]?token|refresh[_ -]?token|token|(?:set[_ -]?)?cookie|api[_ -]?key|pass(?:word|phrase|wd)(?:[_ -]?hash)?|client[_ -]?secret|secret(?:[_ -]?(?:access[_ -]?)?key)?|private[_ -]?key|session[_ -]?id|credential[s]?|authorization|security[_ -]?token|user[_ -]?(?:name|profile)|machine[_ -]?name|computer[_ -]?name)""";
    static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);
    static readonly Regex CredentialAssignment = Pattern(
        """(?<![A-Z0-9_-])["']?""" + CredentialName +
        """["']?(?:[\]"])?[ \t]*[:=](?<value>[^\r\n]*(?:(?:\r\n|\n|\r)[ \t]+[^\r\n]*)*)""");
    static readonly Regex StandaloneAuth = Pattern(
        """(?<![A-Z0-9_-])(?:(?:Bearer|(?:X-)?API[_ -]?KEY|Authorization(?:[ \t]+(?:Basic|Bearer))?)(?:[ \t]+|:[ \t]*)["']?[^\s,;"'<>]+|Basic[ \t]+[A-Z0-9+/]{8,}={0,2})""");
    static readonly Regex PendingCredential = Pattern(
        """(?<![A-Z0-9_-])(?:["']?""" + CredentialName + """["']?\s*[:=]\s*["']?|Bearer|sk-)\s*$""");
    internal static bool NeedsContinuationMask(string line)
    {
        try { return PendingCredential.IsMatch(WithoutInvisibleControls(line)); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    static readonly Regex KnownSecret = Pattern(
        """(?<![A-Z0-9_-])(?:sk-[^\s,;"'<>]+|gh[pousr]_[A-Z0-9_]{12,}|github_pat_[A-Z0-9_]{12,}|AIza[A-Z0-9_-]{20,}|(?:AKIA|ASIA)[A-Z0-9]{16}|eyJ[A-Z0-9_-]{5,}\.[A-Z0-9_-]{5,}\.[A-Z0-9_-]{5,})(?![A-Z0-9_-])""");
    static readonly Regex Email = Pattern(
        """(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+(?![\p{L}\p{N}._%-])""");
    static readonly Regex SteamId = Pattern("""(?<![0-9])7656119[0-9]{10}(?![0-9])""");
    // A private path may contain spaces, credentials or several unquoted
    // components. Mask the rest of that line, including the drive/UNC prefix.
    static readonly Regex PrivatePath = Pattern(
        """(?:[a-z]:\\|(?<![a-z])[a-z]:/|\\\\[^\\/\s]+[\\/])[^\r\n]*""");
    static readonly Regex UserPath = Pattern(
        """(?<prefix>(?:[A-Z]:)?[\\/]+Users[\\/]+)(?<private>[^\\/<>:"|?*\x00-\x1F]+)""");
    static readonly Regex SteamPath = Pattern(
        """(?<prefix>\b(?:Steam(?:Library)?[\\/]+)?userdata[\\/]+)(?<private>[0-9]{1,20})(?=[\\/]|\b)""");
    static readonly Regex SteamVanity = Pattern(
        """(?<prefix>\bsteamcommunity\.com[\\/]+id[\\/]+)(?<private>[A-Z0-9_-]+)""");
    const string Ipv4Octet = """(?:25[0-5]|2[0-4][0-9]|[01]?[0-9]{1,2})""";
    static readonly Regex Ipv4 = Pattern("""(?<![A-Z0-9_.])""" + Ipv4Octet + "(?:[.]" + Ipv4Octet + """){3}(?![A-Z0-9_.])""");
    static readonly Regex EnvironmentLiteral = Pattern("""%(?:USERPROFILE|USERNAME|COMPUTERNAME)%""");
    static readonly Regex EscapeSequence = Pattern("""\\(?:u([0-9A-F]{4})|x([0-9A-F]{2}))""");
    static readonly Regex UrlCredential = Pattern(
        """(?<scheme>[a-z][a-z0-9+.-]*://)[^/@\s:<>]+:[^/@\s<>]+@""");
    static readonly Regex SupplementalLeak = Pattern("""-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----""");
    static readonly Regex EmptyCredentialThenLine = Pattern(
        """(?<![A-Z0-9_-])["']?""" + CredentialName +
        """["']?[ \t]*[:=][ \t]*(?:[|>]|["'])?[ \t]*(?:(?:\r\n|\n|\r)[ \t]*)+[^\r\n]+(?:(?:\r\n|\n|\r)[ \t]+[^\r\n]*)*""");
    static readonly HashSet<string> ContextKeys = new(StringComparer.Ordinal)
    {
        "username", "userprofile", "machine", "machinename", "computername", "hostname", "steamid", "steamid64",
        "steamaccount", "steamaccountid", "userid", "email", "emailaddress", "ipaddress"
    };
    static readonly string[] CredentialSuffixes =
    [
        "authorization", "authtoken", "authenticationtoken", "accesstoken", "refreshtoken", "apikey", "password",
        "passphrase", "passwordhash", "passwd", "secretkey", "secretaccesskey", "privatekey", "clientsecret", "sessionid", "cookie",
        "credential", "credentials", "securitytoken", "bottoken", "jobtoken"
    ];

    readonly Regex? profile;
    readonly Regex[] contextNames;

    public PrivacyRedactor(PrivacyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string userProfile = ValidateContext(context.UserProfile).TrimEnd('\\', '/');
        profile = userProfile.Length == 0 ? null : Pattern(string.Join("""[\\/]+""",
            userProfile.Split(['\\', '/'], StringSplitOptions.None).Select(Regex.Escape))
            + """(?=[\\/]|$|[^\p{L}\p{N}_-])""");
        contextNames = new[] { ValidateContext(context.UserName), ValidateContext(context.MachineName) }
            .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Length)
            .Select(name => Pattern("""(?<![\p{L}\p{N}_])""" + Regex.Escape(name) + """(?![\p{L}\p{N}_])"""))
            .ToArray();
    }

    public string Redact(string text)
    {
        CheckText(text);
        try
        {
            text = WithoutInvisibleControls(text);
            text = EmptyCredentialThenLine.Replace(text, Mask);
            text = CredentialAssignment.Replace(text, Mask);
            text = StandaloneAuth.Replace(text, Mask);
            text = KnownSecret.Replace(text, Mask);
            text = UrlCredential.Replace(text, "${scheme}" + Mask + "@");
            text = PrivatePath.Replace(text, Mask);
            text = UserPath.Replace(text, "${prefix}" + Mask);
            if (profile != null) text = profile.Replace(text, Mask);
            text = SteamPath.Replace(text, "${prefix}" + Mask);
            text = SteamVanity.Replace(text, "${prefix}" + Mask);
            text = EnvironmentLiteral.Replace(text, Mask);
            text = SteamId.Replace(text, Mask);
            text = Email.Replace(text, Mask);
            text = Ipv4.Replace(text, Mask);
            foreach (var pattern in contextNames) text = ReplaceIdentity(text, pattern);
            return text;
        }
        catch (RegexMatchTimeoutException error) { throw new InvalidDataException("诊断文本超过脱敏检查预算。", error); }
    }

    public bool ContainsSensitive(string text)
    {
        CheckText(text);
        try
        {
            string normalized = WithoutInvisibleControls(text);
            if (HasSensitive(normalized)) return true;
            // The output audit also recognizes representations that the redactor does not rewrite.
            for (int pass = 0; pass < 2; pass++)
            {
                string decoded = DecodeAuditView(normalized);
                if (decoded == normalized) break;
                normalized = decoded;
                if (HasSensitive(normalized)) return true;
            }
            return false;
        }
        catch (Exception error) when (error is RegexMatchTimeoutException or UriFormatException)
        {
            throw new InvalidDataException("无法完成诊断内容的二次泄漏检查。", error);
        }
    }

    internal bool ChangesAcrossEscapedForms(string original, string sanitized)
    {
        if (!original.Contains('%') && !original.Contains('\\')) return false;
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                string decoded = DecodeAuditView(original);
                if (decoded == original) break;
                string decodedSanitized = DecodeAuditView(sanitized);
                // A partial match can remove the part that made an encoded sensitive
                // value recognizable. Cross-check against the decoded original first.
                if (HasSensitive(decoded) && Redact(decoded) != decodedSanitized) return true;
                original = decoded;
                sanitized = decodedSanitized;
            }
            return false;
        }
        catch (Exception error) when (error is RegexMatchTimeoutException or UriFormatException)
        {
            throw new InvalidDataException("无法核对诊断文本中的编码表示。", error);
        }
    }

    bool HasSensitive(string value)
    {
        // Canonical placeholders must not turn into an apparent username or credential.
        value = value.Replace(Mask, "<>", StringComparison.Ordinal);
        return CredentialAssignment.IsMatch(value) || EmptyCredentialThenLine.IsMatch(value) || StandaloneAuth.IsMatch(value)
            || KnownSecret.IsMatch(value) || PrivatePath.IsMatch(value) || UserPath.IsMatch(value) || SteamPath.IsMatch(value) || SteamVanity.IsMatch(value)
            || EnvironmentLiteral.IsMatch(value) || SteamId.IsMatch(value) || Email.IsMatch(value) || Ipv4.IsMatch(value)
            || SupplementalLeak.IsMatch(value) || UrlCredential.IsMatch(value) || profile?.IsMatch(value) == true
            || contextNames.Any(pattern => pattern.IsMatch(value));
    }

    internal static bool IsSensitiveKey(string key)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            string normalized = string.Concat(key.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
            if (ContextKeys.Contains(normalized) || normalized is "token" or "secret" or "bearer" or "basic"
                || CredentialSuffixes.Any(suffix => normalized.EndsWith(suffix, StringComparison.Ordinal)))
                return true;
            string decoded = DecodeAuditView(key);
            if (key == decoded) break;
            key = decoded;
        }
        return false;
    }

    internal static bool IsSensitiveNumber(string raw) =>
        decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)
        && decimal.Truncate(value) == value
        && value is >= 76561190000000000m and <= 76561199999999999m;

    static string ReplaceIdentity(string text, Regex pattern)
    {
        // Do not match a caller's context literal inside the placeholder emitted earlier.
        return string.Join(Mask, text.Split(Mask, StringSplitOptions.None).Select(piece => pattern.Replace(piece, Mask)));
    }

    static string DecodeEscape(Match match) => ((char)int.Parse(match.Groups[match.Groups[1].Success ? 1 : 2].Value,
        NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString();

    static string DecodeAuditView(string value) =>
        WithoutInvisibleControls(EscapeSequence.Replace(Uri.UnescapeDataString(value), DecodeEscape));

    static string WithoutInvisibleControls(string value)
    {
        if (!value.Any(ShouldDrop)) return value;
        var result = new StringBuilder(value.Length);
        foreach (char ch in value)
            if (!ShouldDrop(ch)) result.Append(ch);
        return result.ToString();
    }

    static bool ShouldDrop(char ch) =>
        char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')
        || ch == '\uFEFF' || ch is >= '\u200B' and <= '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2060' and <= '\u206F';

    static string ValidateContext(string text)
    {
        if (text == null || text.Length > 512 || text.Any(ShouldDrop) || text.Any(char.IsControl))
            throw new InvalidDataException("诊断脱敏上下文无效。");
        return text.Trim();
    }

    static void CheckText(string text)
    {
        if (text == null || text.Length > MaximumTextLength) throw new InvalidDataException("诊断文本超出脱敏预算。");
    }

    static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
}
