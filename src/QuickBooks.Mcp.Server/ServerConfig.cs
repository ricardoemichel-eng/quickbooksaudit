using System.Collections;
using System.Globalization;
using System.Text.Json;
using QuickBooks.Mcp.Core.Session;
using QuickBooks.Mcp.Server.Writes;

namespace QuickBooks.Mcp.Server;

/// <summary>Raised for an invalid setting; the message is meant for the user.</summary>
public sealed class ConfigException(string message) : Exception(message);

/// <summary>
/// Server settings. Precedence: command-line args, then <c>QB_*</c> environment variables,
/// then the JSON config file (<c>--config path</c> or <c>QB_CONFIG</c>).
/// Names are the same everywhere: <c>COMPANY_FILE</c>, <c>--company-file</c>, <c>"company_file"</c>.
/// </summary>
public sealed class ServerConfig
{
    private static readonly string[] Keys =
        ["COMPANY_FILE", "MODE", "ALLOW_WRITES", "ENABLE_WRITE", "ENABLE_UPDATE", "ENABLE_DELETE", "WRITE_ALLOW", "AUDIT_LOG", "ALLOW_PAYROLL", "REDACT", "TIMEOUT_SECONDS", "MAX_RETRIES", "LOG_LEVEL", "LOG_FILE", "CACHE_SECONDS", "CONFIRM_WRITES", "HTTP", "HTTP_PORT", "HTTP_KEY", "HTTP_ALLOW_WRITES", "AUDIT_LOCK"];

    /// <summary>Connection settings passed to the QuickBooks client.</summary>
    public required QbOptions Qb { get; init; }

    /// <summary>Which kinds of change are enabled. None by default; ALLOW_WRITES enables all.</summary>
    public WriteOp Writes { get; init; }

    /// <summary>Entities writes are limited to (QB_WRITE_ALLOW=Invoice,Customer); null means any.</summary>
    public IReadOnlyList<string>? WriteAllow { get; init; }

    /// <summary>Whether payroll data and the payroll tools are available. Off by default, separately from REDACT.</summary>
    public bool AllowPayroll { get; init; }

    /// <summary>Ask the user to approve every create and update too (deletes and voids are always confirmed).</summary>
    public bool ConfirmWrites { get; init; }

    /// <summary>Where writes are recorded (JSON lines, no record data).</summary>
    public string AuditLogPath { get; init; } = QuickBooks.Mcp.Server.Writes.AuditLog.DefaultPath;

    /// <summary>Whether sensitive data (tax IDs, bank and card numbers, payroll) is redacted from results. On by default.</summary>
    public bool Redact { get; init; }

    /// <summary>Minimum log level name (Trace..Critical).</summary>
    public string LogLevel { get; init; } = "Information";

    /// <summary>How long replies for rarely-changing lists (accounts, items, classes...) are remembered. 0 turns the cache off.</summary>
    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional file to append log lines to, besides stderr. Logs hold no company data.</summary>
    public string? LogFile { get; init; }

    /// <summary>Serve MCP over HTTP on this computer's loopback address instead of stdio. Every request needs the access key.</summary>
    public bool Http { get; init; }

    /// <summary>The loopback port for <see cref="Http"/>.</summary>
    public int HttpPort { get; init; } = 8765;

    /// <summary>The access key for <see cref="Http"/>; null means use (or create) the key file.</summary>
    public string? HttpKey { get; init; }

    /// <summary>
    /// Audit lock: the server can only read. Writes stay off, redaction stays on, payroll stays hidden, and every
    /// request is checked at the point it is sent (<see cref="ReadOnlyQbClient"/>). Settings that contradict it stop the server.
    /// </summary>
    public bool AuditLock { get; init; }

    /// <summary>Loads and validates the settings.</summary>
    public static ServerConfig Load(string[] args, IDictionary environment)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cli = ParseArgs(args);

        var env = (string key) => environment["QB_" + key] as string;
        var configPath = cli.GetValueOrDefault("CONFIG") ?? env("CONFIG");
        if (configPath is not null) ReadFile(configPath, values);
        foreach (var key in Keys)
        {
            if (env(key) is { Length: > 0 } fromEnv) values[key] = fromEnv;
            if (cli.TryGetValue(key, out var fromCli)) values[key] = fromCli;
        }

        var defaults = new QbOptions();
        var writes = ParseWrites(values);
        var http = ParseBool(values, "HTTP", fallback: false);
        if (http && writes != WriteOp.None && !ParseBool(values, "HTTP_ALLOW_WRITES", fallback: false))
            throw new ConfigException("--http serves your books outside this program, so changes are refused unless you also pass --http-allow-writes.");
        var auditLock = ParseBool(values, "AUDIT_LOCK", fallback: false);
        if (auditLock) EnsureAuditLockConsistent(values, writes);
        if (values.GetValueOrDefault("HTTP_KEY") is { Length: < 16 })
            throw new ConfigException("HTTP_KEY must be at least 16 characters.");

        return new ServerConfig
        {
            Qb = new QbOptions
            {
                CompanyFile = values.GetValueOrDefault("COMPANY_FILE"),
                Mode = values.TryGetValue("MODE", out var mode)
                    ? ParseEnum<QbFileMode>("MODE", mode.ToLowerInvariant() switch { "any" => "DoNotCare", "single" => "SingleUser", "multi" => "MultiUser", _ => mode })
                    : defaults.Mode,
                Timeout = TimeSpan.FromSeconds(ParseInt(values, "TIMEOUT_SECONDS", (int)defaults.Timeout.TotalSeconds, 1)),
                MaxRetries = ParseInt(values, "MAX_RETRIES", defaults.MaxRetries, 0),
            },
            Writes = writes,
            AuditLock = auditLock,
            Http = http,
            HttpPort = ParseInt(values, "HTTP_PORT", 8765, 1),
            HttpKey = values.GetValueOrDefault("HTTP_KEY"),
            WriteAllow = values.TryGetValue("WRITE_ALLOW", out var allow)
                ? allow.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null,
            Redact = ParseBool(values, "REDACT", fallback: true),
            AllowPayroll = ParseBool(values, "ALLOW_PAYROLL", fallback: false),
            ConfirmWrites = ParseBool(values, "CONFIRM_WRITES", fallback: false),
            AuditLogPath = values.GetValueOrDefault("AUDIT_LOG") ?? QuickBooks.Mcp.Server.Writes.AuditLog.DefaultPath,
            LogFile = values.GetValueOrDefault("LOG_FILE"),
            CacheLifetime = TimeSpan.FromSeconds(ParseInt(values, "CACHE_SECONDS", 30, 0)),
            LogLevel = values.TryGetValue("LOG_LEVEL", out var level)
                ? ParseEnum<LogLevelName>("LOG_LEVEL", level).ToString()
                : "Information",
        };
    }

    // Refuses to start rather than silently ignoring a setting the user asked for: the promise of the lock is "nothing can change".
    private static void EnsureAuditLockConsistent(Dictionary<string, string> values, WriteOp writes)
    {
        var conflicts = new List<string>();
        if (writes != WriteOp.None) conflicts.Add("ALLOW_WRITES / ENABLE_WRITE / ENABLE_UPDATE / ENABLE_DELETE");
        if (ParseBool(values, "HTTP_ALLOW_WRITES", fallback: false)) conflicts.Add("HTTP_ALLOW_WRITES");
        if (!ParseBool(values, "REDACT", fallback: true)) conflicts.Add("REDACT=false");
        if (ParseBool(values, "ALLOW_PAYROLL", fallback: false)) conflicts.Add("ALLOW_PAYROLL");
        if (values.ContainsKey("WRITE_ALLOW")) conflicts.Add("WRITE_ALLOW");
        if (conflicts.Count > 0)
            throw new ConfigException($"AUDIT_LOCK is on, so the server can only read with redaction on; remove {string.Join(", ", conflicts)} or turn AUDIT_LOCK off.");
    }

    // "--allow-writes" is a flag; "--mode multi" and "--mode=multi" carry a value.
    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var (name, inline) = args[i][2..].Split('=', 2) is [var n, var v] ? (n, v) : (args[i][2..], null);
            var key = name.Replace('-', '_').ToUpperInvariant();
            result[key] = inline ?? (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : "true");
        }

        return result;
    }

    private static void ReadFile(string path, Dictionary<string, string> values)
    {
        if (!File.Exists(path)) throw new ConfigException($"Config file not found: {path}");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var p in doc.RootElement.EnumerateObject())
                values[p.Name.ToUpperInvariant()] = p.Value.ToString();
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Config file {path} is not valid JSON: {ex.Message}");
        }
    }

    private static WriteOp ParseWrites(Dictionary<string, string> values)
    {
        var all = ParseBool(values, "ALLOW_WRITES", fallback: false);
        var ops = WriteOp.None;
        if (all || ParseBool(values, "ENABLE_WRITE", fallback: false)) ops |= WriteOp.Create;
        if (all || ParseBool(values, "ENABLE_UPDATE", fallback: false)) ops |= WriteOp.Update;
        if (all || ParseBool(values, "ENABLE_DELETE", fallback: false)) ops |= WriteOp.Delete;
        return ops;
    }

    private static bool ParseBool(Dictionary<string, string> values, string key, bool fallback) =>
        !values.TryGetValue(key, out var text) ? fallback
        : bool.TryParse(text, out var b) ? b
        : throw new ConfigException($"{key} must be true or false, not '{text}'.");

    private static int ParseInt(Dictionary<string, string> values, string key, int fallback, int min) =>
        !values.TryGetValue(key, out var text) ? fallback
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min ? n
        : throw new ConfigException($"{key} must be a whole number >= {min}, not '{text}'.");

    private static T ParseEnum<T>(string key, string text) where T : struct, Enum =>
        Enum.TryParse<T>(text, ignoreCase: true, out var v) && Enum.IsDefined(v) ? v
        : throw new ConfigException($"{key} must be one of {string.Join(", ", Enum.GetNames<T>())}, not '{text}'.");
}

/// <summary>Accepted LOG_LEVEL values (same names as Microsoft.Extensions.Logging).</summary>
internal enum LogLevelName { Trace, Debug, Information, Warning, Error, Critical }
