using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>Read-only environment and persistence probes used by doctor/export.</summary>
public static class DiagnosticEnvironmentService
{
    private static readonly Regex s_absolutePath = new(
        @"(?<![A-Za-z])(?:[A-Za-z]:[\\/]|\\\\)[^\s""'<>|,;\]\}]+(?:[ \t]+(?![A-Za-z_][A-Za-z0-9_.-]*[=:])[^\s""'<>|,;\]\}]+)*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private static readonly Regex s_bareUrl = new(
        @"\bhttps?://[^\s""'<>|)\]},;]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions s_indentedJsonOptions = new() { WriteIndented = true };
    private static readonly Regex s_bearerValue = new(
        @"\bBearer\s+[^,\s}\]]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex s_obviousSecretToken = new(
        @"(?<![A-Za-z0-9_])(?:secret|token|api[-_]?key)[-][A-Za-z0-9_-]+(?![A-Za-z0-9_])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Credential keywords use a trailing lookaround boundary instead of \b
    // because \b treats '_' as a word character and therefore never matches
    // before "client_secret" or after "my_api_key". No prefix boundary: an
    // underscore-prefixed form such as my_api_key must still match, and a
    // keyword directly followed by ':' or '=' is a credential assignment.
    private static readonly Regex s_secretValue = new(
        @"(?:password|passwd|pass|pwd|token|secret|client[-_]?secret|api[-_]?key|authorization|credential)(?![-_A-Za-z0-9])\s*[:=]\s*(?:""[^""]*""|'[^']*'|[^,\s}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex s_urlCredentials = new(
        @"([A-Za-z][A-Za-z0-9+.\-]*://)[^\s/:@]+:[^\s/@]+@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Explicit title-marker convention for log emission: window titles are
    /// wrapped as <c>title<'...'></c> so export sanitization can redact them
    /// structurally. Any line carrying the marker loses its title content
    /// during SanitizeText, independent of the log-tail allow/deny lists.
    /// </summary>
    public const string TitleMarkerPrefix = "title<'";
    public const string TitleMarkerSuffix = "'>";

    private static readonly Regex s_titleMarker = new(
        Regex.Escape(TitleMarkerPrefix) + "[^']*" + Regex.Escape(TitleMarkerSuffix),
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Wraps a window title in the documented redaction marker.</summary>
    public static string FormatTitleMarker(string? title)
        => TitleMarkerPrefix + (title ?? string.Empty).Replace("'", string.Empty) + TitleMarkerSuffix;

    // Compiled once per process so routine log-path RedactPath calls never
    // allocate fresh uncompiled Regex instances per invocation.
    private static readonly Regex? s_userNameRegex = CreateTokenRegex(Environment.UserName, minLength: 1);
    private static readonly Regex? s_machineNameRegex = CreateTokenRegex(Environment.MachineName, minLength: 3);
    private static readonly Regex? s_userDomainNameRegex =
        !string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Environment.UserDomainName, Environment.UserName, StringComparison.OrdinalIgnoreCase)
            ? CreateTokenRegex(Environment.UserDomainName, minLength: 3)
            : null;

    private static Regex? CreateTokenRegex(string? token, int minLength)
        => !string.IsNullOrWhiteSpace(token) && token.Length >= minLength
            ? new Regex("(?i)(?<![A-Za-z0-9_])" + Regex.Escape(token) + "(?![A-Za-z0-9_])",
                RegexOptions.Compiled | RegexOptions.CultureInvariant)
            : null;

    public static WindowsEnvironmentSnapshot CaptureWindows()
    {
        var result = new WindowsEnvironmentSnapshot
        {
            OsVersion = Environment.OSVersion.VersionString,
            Runtime = RuntimeInformation.FrameworkDescription,
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
        };

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            result.RawProductName = ReadRegistryString(key, "ProductName");
            result.DisplayVersion = ReadRegistryString(key, "DisplayVersion");
            result.Build = ReadRegistryString(key, "CurrentBuild");
            result.Revision = ReadRegistryString(key, "UBR");
            result.ProductName = NormalizeWindowsProductName(result.RawProductName, result.Build);
            result.ProductFamily = GetWindowsProductFamily(result.Build, result.RawProductName);
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException)
        {
            result.RawProductName = "unavailable (registry-read-failed)";
            result.ProductName = "unavailable (registry-read-failed)";
            result.ProductFamily = "unavailable (registry-read-failed)";
        }

        if (NativeMethods.IsProcessElevated(
                NativeMethods.GetCurrentProcessId(), out bool elevated, out string? elevationError))
        {
            result.IsElevated = elevated;
            result.ElevationStatus = elevated ? "elevated" : "standard-user";
        }
        else
        {
            // The error detail comes straight from the probe overload; calling
            // FormatLastError here would read whatever the last P/Invoke left
            // behind, not the elevation probe's failure.
            result.ElevationStatus = "unavailable (" + (elevationError ?? "probe-failed") + ")";
        }

        try
        {
            result.SessionId = Process.GetCurrentProcess().SessionId;
        }
        catch
        {
            result.SessionId = -1;
        }
        return result;
    }

    public static List<MonitorSnapshot> CaptureMonitors()
        => EnvironmentFingerprint.CaptureMonitors();

    public static List<DisplayAdapterSnapshot> CaptureDisplayAdapters()
    {
        var adapters = new List<DisplayAdapterSnapshot>();
        try
        {
            for (uint i = 0; i < 32; i++)
            {
                var device = new NativeMethods.DISPLAY_DEVICE
                {
                    cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>(),
                };
                if (!NativeMethods.EnumDisplayDevices(null, i, ref device, 0))
                    break;
                adapters.Add(new DisplayAdapterSnapshot
                {
                    Index = (int)i,
                    Name = EmptyAsUnavailable(device.DeviceName),
                    Description = EmptyAsUnavailable(device.DeviceString),
                    DeviceId = EmptyAsUnavailable(device.DeviceId),
                    DriverVersion = ReadDisplayDriverVersion(device.DeviceKey),
                });
            }
        }
        catch (Exception ex)
        {
            adapters.Add(new DisplayAdapterSnapshot
            {
                Index = 0,
                Status = $"unavailable ({Classify(ex)})",
            });
        }
        if (adapters.Count == 0)
        {
            adapters.Add(new DisplayAdapterSnapshot
            {
                Index = 0,
                Status = "unavailable (no display adapters returned)",
            });
        }
        return adapters;
    }

    public static PersistenceSnapshot InspectPersistence()
    {
        string directory = ProductStorage.Current.EffectiveDirectory;
        string statePath = Path.Combine(directory, "state.json");
        string journalPath = Path.Combine(directory, "hidden-windows.json");
        string logPath = Path.Combine(directory, "logs", "TabDock.log");
        var result = new PersistenceSnapshot
        {
            LogExists = File.Exists(logPath),
        };

        InspectJsonFile(statePath, isState: true, result);
        InspectJsonFile(journalPath, isState: false, result);
        InspectSettingsFile(Path.Combine(directory, "settings.json"), result);
        try
        {
            PendingRecoveryCatalog pending = PendingRecoveryService.Discover(directory);
            int pendingCount = pending.Files.Count(file => file.HasUnresolvedEvidence);
            result.PendingJournalFileCount = pendingCount;
            result.PendingJournalStatus = pending.Error
                ?? (pendingCount == 0 ? "absent" : "manual-recovery-pending");
        }
        catch (UnauthorizedAccessException)
        {
            result.PendingJournalStatus = "unreadable (access-denied)";
        }
        catch (IOException)
        {
            result.PendingJournalStatus = "unreadable (io-error)";
        }
        return result;
    }

    public static string ReadRecentLogText(int maxCharacters = 200_000)
    {
        string path = Path.Combine(ProductStorage.Current.EffectiveDirectory, "logs", "TabDock.log");
        try
        {
            if (!File.Exists(path))
                return "unavailable (log-absent)";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxCharacters)
            {
                stream.Seek(-maxCharacters, SeekOrigin.End);
                // Align to the next line boundary so the tail never begins with
                // the truncated half of a multi-byte UTF-8 sequence (U+FFFD).
                int byteRead = stream.ReadByte();
                while (byteRead != -1 && byteRead != '\n')
                    byteRead = stream.ReadByte();
            }
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = reader.ReadToEnd();
            return stream.Position > maxCharacters ? "[tail truncated]\r\n" + text : text;
        }
        catch (UnauthorizedAccessException)
        {
            return "unavailable (access-denied)";
        }
        catch (IOException)
        {
            return "unavailable (io-error)";
        }
    }

    /// <summary>
    /// Keeps only support-relevant tagged log lines and removes quoted values,
    /// user-profile paths, and known title/name-bearing records. The raw log is
    /// never placed in a support bundle.
    /// </summary>
    public static string ReadSanitizedRecentLogText(int maxCharacters = 200_000)
    {
        string raw = ReadRecentLogText(maxCharacters);
        if (raw.StartsWith("unavailable", StringComparison.OrdinalIgnoreCase))
            return raw;
        return SanitizeLogTail(raw);
    }

    /// <summary>
    /// Pure line filter over raw log text so self-tests can exercise the
    /// allow/deny and retention rules without touching the real log file.
    /// </summary>
    internal static string SanitizeLogTail(string raw)
    {
        var lines = new List<string>();
        foreach (string rawLine in raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine;
            if (line.Contains("Created group", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Shepherd-captured", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Shepherd-released", StringComparison.OrdinalIgnoreCase)
                || line.Contains("title changed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Quarantined corrupt", StringComparison.OrdinalIgnoreCase))
                continue;
            // Exception evidence always survives: a crash report without its
            // exception lines is useless to support. Stack-frame lines
            // ("   at Type.Method(...)") are retained alongside EXCEPTION tags.
            bool exceptionShaped = line.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase)
                || line.TrimStart().StartsWith("at ", StringComparison.Ordinal);
            if (!exceptionShaped
                && !line.Contains("BUILD[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("ENV[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("STATE[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("LAYOUT[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("SHEPHERD[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("WinEvent", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("EVENT_", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("STARTUP[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("SPLIT[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("CHROME[", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("DIAGNOSTICS[", StringComparison.OrdinalIgnoreCase))
                continue;
            line = SanitizeText(line);
            line = Regex.Replace(line, "'[^']*'", "'<redacted>'");
            lines.Add(line);
        }
        return string.Join(Environment.NewLine, lines.TakeLast(1200));
    }

    /// <summary>
    /// Sanitizes a value that is known to be a path. Kept as an alias for
    /// SanitizeText for call-site readability; the general sanitizer already
    /// handles profile-root substitution, embedded absolute paths, and
    /// credential-like content, so no separate path-only rule exists.
    /// </summary>
    public static string RedactPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "unavailable";
        return SanitizeText(path);
    }

    /// <summary>
    /// Sanitizes arbitrary report text, not just a value known to be a path.
    /// Support data contains timestamped log lines, JSON-escaped strings, and
    /// diagnostic exception text, so prefix-only replacement is insufficient.
    /// Known profile roots are replaced in both Windows separator forms and a
    /// conservative absolute-path pass catches embedded executable/temp paths.
    /// Credential-like values are removed before any bundle entry is written.
    /// </summary>
    public static string SanitizeText(string? text)
    {
        if (text == null)
            return "unavailable";

        string result = text;
        // Structural title redaction: any documented title<'...'> marker loses
        // its content before any other pass, independent of allow/deny lists.
        result = s_titleMarker.Replace(result, TitleMarkerPrefix + "<redacted-title>" + TitleMarkerSuffix);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            result = ReplacePathVariants(result, appData, "%APPDATA%");
        if (!string.IsNullOrWhiteSpace(userProfile))
            result = ReplacePathVariants(result, userProfile, "%USERPROFILE%");

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            result = ReplacePathVariants(result, localAppData, "%LOCALAPPDATA%");

        string domainUser = Environment.UserDomainName + "\\" + Environment.UserName;
        if (!string.IsNullOrWhiteSpace(Environment.UserDomainName)
            && !string.IsNullOrWhiteSpace(Environment.UserName))
        {
            result = ReplacePathVariants(result, domainUser, "<user>");
        }

        if (s_userNameRegex != null)
            result = s_userNameRegex.Replace(result, "<user>");

        if (s_machineNameRegex != null)
            result = s_machineNameRegex.Replace(result, "<machine>");

        if (s_userDomainNameRegex != null)
            result = s_userDomainNameRegex.Replace(result, "<domain>");

        result = s_absolutePath.Replace(result, static match =>
        {
            string value = match.Value;
            // Preserve a single trailing ')' when the path itself does not
            // contain '(' (e.g. "(C:\foo\bar.txt)"), while still redacting
            // paths with parenthesized segments such as "C:\Program Files (x86)\App.exe".
            if (value.EndsWith(')') && !value.Contains('('))
                return "<path>)";
            return "<path>";
        });
        result = s_bareUrl.Replace(result, "<url>");
        result = s_urlCredentials.Replace(result, "$1<redacted>@");
        // Bearer values are removed before the keyword pass so an
        // "Authorization: Bearer <token>" pair cannot leak the token as the
        // keyword rule's captured value.
        result = s_bearerValue.Replace(result, "Bearer <redacted>");
        result = s_secretValue.Replace(result, match =>
        {
            int separator = match.Value.IndexOfAny(new[] { ':', '=' });
            return separator >= 0 ? match.Value[..(separator + 1)] + "<redacted>" : "<redacted>";
        });
        result = s_obviousSecretToken.Replace(result, "<redacted>");
        return result;
    }

    /// <summary>Sanitizes JSON values while preserving a parseable JSON document.</summary>
    internal static string SanitizeJsonText(string json)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(json);
            if (root == null)
                return SanitizeText(json);
            root = SanitizeJsonNode(root)!;
            return root.ToJsonString(s_indentedJsonOptions);
        }
        catch (JsonException)
        {
            return SanitizeText(json);
        }
    }

    /// <summary>
    /// Sanitizes one JSONL record and returns it as a single compact line.
    /// The pretty-printing overload above would break the JSONL framing by
    /// re-indenting each record across multiple lines.
    /// </summary>
    internal static string SanitizeJsonLine(string json)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(json);
            if (root == null)
                return SanitizeText(json);
            root = SanitizeJsonNode(root)!;
            return root.ToJsonString();
        }
        catch (JsonException)
        {
            return SanitizeText(json);
        }
    }

    private static JsonNode? SanitizeJsonNode(JsonNode? node)
    {
        if (node == null)
            return null;
        if (node is JsonObject obj)
        {
            var sanitized = new JsonObject();
            foreach (KeyValuePair<string, JsonNode?> property in obj.ToList())
            {
                if (IsSensitiveKey(property.Key))
                {
                    sanitized[property.Key] = "<redacted>";
                }
                else
                {
                    sanitized[property.Key] = SanitizeJsonNode(property.Value);
                }
            }
            return sanitized;
        }
        if (node is JsonArray array)
        {
            var sanitized = new JsonArray();
            for (int i = 0; i < array.Count; i++)
            {
                sanitized.Add(SanitizeJsonNode(array[i]));
            }
            return sanitized;
        }
        if (node is JsonValue value && value.TryGetValue<string>(out string? text) && text != null)
        {
            return JsonValue.Create(SanitizeText(text));
        }
        return node.DeepClone();
    }

    private static bool IsSensitiveKey(string key)
    {
        string normalized = new(key.Where(char.IsLetterOrDigit).ToArray());
        return normalized.Equals("pass", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("pwd", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("password", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("passwd", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("token", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("authorization", StringComparison.OrdinalIgnoreCase);
    }

    public static string HashTitle(string? title)
    {
        string value = title ?? string.Empty;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..16];
    }

    public static string FormatHwnd(IntPtr hwnd)
        => hwnd == IntPtr.Zero ? "0x0" : $"0x{hwnd.ToInt64():X}";

    internal static string ClassifyJsonText(string json, bool isState)
    {
        if (isState)
            return ClassifyStateJson(json, out _, out _, out _);

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "corrupt (root-not-object)";
            return StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(root, "Entries", out JsonElement value)
                && value.ValueKind == JsonValueKind.Array
                ? "valid"
                : "corrupt (required-array-missing)";
        }
        catch (JsonException)
        {
            return "corrupt (malformed-json)";
        }
    }

    /// <summary>
    /// Pure, read-only state classification shared by the doctor report and its
    /// self-tests. Invalid root schema metadata is reported, never thrown, and
    /// no persistence instance is constructed (so no file is quarantined).
    /// </summary>
    internal static string ClassifyStateJson(
        string json,
        out int? schemaVersion,
        out int groupCount,
        out int persistedMemberMetadataCount)
    {
        schemaVersion = null;
        groupCount = 0;
        persistedMemberMetadataCount = 0;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "corrupt (root-not-object)";

            StateSchemaVersionKind versionKind = StateSchemaVersionPolicy.Classify(
                root, out int version, out _);
            string status;
            switch (versionKind)
            {
                case StateSchemaVersionKind.Corrupt:
                    status = "corrupt (invalid-schema-version)";
                    break;
                case StateSchemaVersionKind.Unsupported:
                    schemaVersion = version;
                    status = "unsupported (future-schema-version)";
                    break;
                case StateSchemaVersionKind.Missing:
                    status = "valid (legacy-version-absent)";
                    break;
                default:
                    schemaVersion = version;
                    status = "valid";
                    break;
            }

            // The unsupported future-schema result is authoritative: a future
            // schema need not retain today's Groups layout, so an absent or
            // differently shaped Groups property must not relabel unknown
            // future bytes as supported-schema corruption. Metadata below
            // stays best effort. Supported/legacy roots keep the structural
            // corruption check because their shape is defined by this schema.
            bool hasGroupsArray = StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(
                root, "Groups", out JsonElement groups)
                && groups.ValueKind == JsonValueKind.Array;

            if (hasGroupsArray)
            {
                groupCount = groups.GetArrayLength();
                foreach (JsonElement group in groups.EnumerateArray())
                {
                    if (group.ValueKind == JsonValueKind.Object
                        && StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(group, "Tabs", out JsonElement tabs)
                        && tabs.ValueKind == JsonValueKind.Array)
                        persistedMemberMetadataCount += tabs.GetArrayLength();
                }
            }

            if (!hasGroupsArray
                && versionKind != StateSchemaVersionKind.Unsupported
                && versionKind != StateSchemaVersionKind.Corrupt)
            {
                return "corrupt (required-array-missing)";
            }

            return status;
        }
        catch (JsonException)
        {
            return "corrupt (malformed-json)";
        }
    }

    private static void InspectJsonFile(string path, bool isState, PersistenceSnapshot result)
    {
        if (!File.Exists(path))
        {
            if (isState) result.StateStatus = "absent";
            else result.JournalStatus = "absent";
            return;
        }

        try
        {
            string json = File.ReadAllText(path);
            if (isState)
            {
                result.StateStatus = ClassifyStateJson(
                    json,
                    out int? schemaVersion,
                    out int groupCount,
                    out int persistedMemberMetadataCount);
                result.SchemaVersion = schemaVersion;
                result.GroupCount = groupCount;
                result.PersistedMemberMetadataCount = persistedMemberMetadataCount;
                return;
            }

            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("root is not an object");

            if (!StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(root, "Entries", out JsonElement entries)
                || entries.ValueKind != JsonValueKind.Array)
                throw new JsonException("Entries array is missing");
            result.JournalEntryCount = entries.GetArrayLength();
            result.JournalStatus = "valid";
        }
        catch (JsonException)
        {
            if (isState) result.StateStatus = "corrupt (malformed-json)";
            else result.JournalStatus = "corrupt (malformed-json)";
        }
        catch (UnauthorizedAccessException)
        {
            if (isState) result.StateStatus = "unreadable (access-denied)";
            else result.JournalStatus = "unreadable (access-denied)";
        }
        catch (IOException)
        {
            if (isState) result.StateStatus = "unreadable (io-error)";
            else result.JournalStatus = "unreadable (io-error)";
        }
    }

    private static string ReadRegistryString(RegistryKey? key, string name)
        => key?.GetValue(name)?.ToString() ?? "unavailable";

    /// <summary>
    /// Windows 11 starts at build 22000. Some Windows 11 installations keep a
    /// registry ProductName beginning with "Windows 10" (for example Windows 11
    /// Enterprise LTSC), so the raw value is preserved separately in
    /// RawProductName while this value supplies an accurate display label.
    /// A real Windows 10 build is never relabeled because the build number is
    /// the deciding evidence.
    /// </summary>
    internal static string NormalizeWindowsProductName(string? rawProductName, string? build)
    {
        string raw = string.IsNullOrWhiteSpace(rawProductName) ? "unavailable" : rawProductName.Trim();
        if (!TryParseBuild(build, out int buildNumber) || buildNumber < 22000)
            return raw;

        int windows10Index = raw.IndexOf("Windows 10", StringComparison.OrdinalIgnoreCase);
        if (windows10Index >= 0)
        {
            return raw[..windows10Index] + "Windows 11" + raw[(windows10Index + "Windows 10".Length)..];
        }

        return raw.Contains("Windows 11", StringComparison.OrdinalIgnoreCase)
            ? raw
            : $"Windows 11 (build {buildNumber}; raw ProductName: {raw})";
    }

    /// <summary>
    /// Build-inferred family label. The build number is reliable evidence even
    /// when registry branding is stale; the raw registry value is the fallback
    /// when no build could be parsed.
    /// </summary>
    internal static string GetWindowsProductFamily(string? build, string? rawProductName)
    {
        if (TryParseBuild(build, out int buildNumber))
            return buildNumber >= 22000 ? "Windows 11" : "Windows 10 or earlier";
        if (!string.IsNullOrWhiteSpace(rawProductName)
            && rawProductName.Contains("Windows 11", StringComparison.OrdinalIgnoreCase))
            return "Windows 11 (raw registry evidence)";
        if (!string.IsNullOrWhiteSpace(rawProductName)
            && rawProductName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
            return "Windows 10 (raw registry evidence)";
        return "unavailable";
    }

    private static bool TryParseBuild(string? build, out int buildNumber)
    {
        buildNumber = 0;
        if (string.IsNullOrWhiteSpace(build))
            return false;
        // CurrentBuild is a plain decimal like "22631" on supported targets.
        return int.TryParse(build.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out buildNumber);
    }

    private static string ReadDisplayDriverVersion(string? deviceKey)
    {
        if (string.IsNullOrWhiteSpace(deviceKey))
            return "unavailable (registry-key-not-returned)";
        const string machinePrefix = @"\Registry\Machine\";
        if (!deviceKey.StartsWith(machinePrefix, StringComparison.OrdinalIgnoreCase))
            return "unavailable (registry-key-unrecognized)";
        try
        {
            string subKey = deviceKey[machinePrefix.Length..];
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(subKey);
            string? version = key?.GetValue("DriverVersion")?.ToString();
            return string.IsNullOrWhiteSpace(version) ? "unavailable (registry-value-not-returned)" : version;
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException)
        {
            return "unavailable (registry-read-failed)";
        }
    }

    private static string EmptyAsUnavailable(string? value)
        => string.IsNullOrWhiteSpace(value) ? "unavailable" : value.Trim();

    private static string ReplacePathVariants(string value, string path, string replacement)
    {
        string slash = path.Replace('\\', '/');
        string backslash = path.Replace('/', '\\');
        string result = value.Replace(path, replacement, StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(slash, path, StringComparison.Ordinal))
            result = result.Replace(slash, replacement, StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(backslash, path, StringComparison.Ordinal))
            result = result.Replace(backslash, replacement, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static string Classify(Exception ex)
        => ex switch
        {
            UnauthorizedAccessException => "access-denied",
            IOException => "io-error",
            _ => "probe-failed",
        };

    private static void InspectSettingsFile(string path, PersistenceSnapshot result)
    {
        try
        {
            if (!File.Exists(path))
            {
                result.SettingsStatus = "absent";
                result.SettingsSummary = "defaults";
                return;
            }

            string json = File.ReadAllText(path);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                result.SettingsStatus = "corrupt";
                result.SettingsSummary = "invalid-root";
                return;
            }

            if (StateSchemaVersionPolicy.TryGetPropertyIgnoreCase(doc.RootElement, "Version", out JsonElement versionEl))
            {
                if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out int v) || v < 1)
                {
                    result.SettingsStatus = "corrupt";
                    result.SettingsSummary = "invalid-version";
                    return;
                }
                if (v > UserSettings.CurrentVersion)
                {
                    result.SettingsStatus = $"unsupported-future-v{v}";
                    result.SettingsSummary = $"schema=v{v} (read-only defaults)";
                    return;
                }
            }

            UserSettings? parsed = JsonSerializer.Deserialize(json, TabDockJsonContext.Default.UserSettings);
            if (parsed == null)
            {
                result.SettingsStatus = "corrupt";
                result.SettingsSummary = "null-payload";
                return;
            }
            parsed.NormalizeInPlace();
            result.SettingsStatus = $"valid-v{parsed.Version}";
            result.SettingsSummary = $"theme={parsed.Appearance.ThemeMode}, density={parsed.Appearance.DensityMode}, "
                + $"middleClick={parsed.TabBehavior.MiddleClickAction}, restore={parsed.Intelligence.StartupRestoreMode}, "
                + $"allowLaunch={parsed.Intelligence.AllowTemplateAppLaunch}, autoGroup={parsed.Intelligence.EnableAutoGroupRules}";
        }
        catch (JsonException)
        {
            result.SettingsStatus = "corrupt";
            result.SettingsSummary = "malformed-json";
        }
        catch (UnauthorizedAccessException)
        {
            result.SettingsStatus = "unreadable (access-denied)";
            result.SettingsSummary = "unavailable";
        }
        catch (IOException)
        {
            result.SettingsStatus = "unreadable (io-error)";
            result.SettingsSummary = "unavailable";
        }
    }
}
