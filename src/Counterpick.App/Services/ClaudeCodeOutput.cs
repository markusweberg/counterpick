using System.Text.Json;

namespace Counterpick.App.Services;

/// <summary>Where the player's Claude Code stands, as the UI shows it.</summary>
/// <param name="State">
/// <c>ready</c>, <c>missing</c> (no claude.exe found), <c>signedOut</c>,
/// <c>apiAccount</c> (signed in, but to a Console API account rather than a Claude plan),
/// or <c>error</c> (the status check itself failed).
/// </param>
/// <param name="Plan">The plan type Claude Code reports ("pro", "max", ...), or the cloud provider.</param>
public sealed record ClaudeStatus(string State, string? Version, string? Plan, string? Detail)
{
    public bool Ready => State == "ready";
}

/// <summary>What one <c>claude -p</c> call produced, already judged.</summary>
/// <param name="Json">The schema-checked answer (<c>structured_output</c>), as raw JSON text.</param>
public sealed record ClaudeCodeReply(string Json, string? Model, string Trace);

/// <summary>
/// Reads what the Claude Code CLI prints, with no process handling, so the data tests
/// can cover every shape the Phase 0 spike found (docs/CLAUDE-CODE-MIGRATION.md).
///
/// The rules that matter:
/// - Success is <c>is_error</c> false, a <c>structured_output</c>, and exit code 0.
///   Never <c>subtype</c>: an auth failure reports <c>subtype: "success"</c>.
/// - Only a Claude plan sign-in, or a cloud provider set up by an employer, counts as
///   ready. A Console account would bill an API account, which is what this app moved away from.
/// - Only <c>loggedIn</c>, <c>authMethod</c>, <c>apiProvider</c> and <c>subscriptionType</c>
///   are read from <c>claude auth status</c>. It also prints the account's email and org,
///   which this app has no business reading or logging.
/// </summary>
public static class ClaudeCodeOutput
{
    /// <summary>Thrown for a failure worth one quiet retry: another Claude Code process was refreshing the login.</summary>
    public sealed class Transient(string message) : InvalidOperationException(message);

    /// <summary>Thrown when the call failed because Claude Code is not signed in usefully. The UI re-checks status.</summary>
    public sealed class NotSignedIn(string message) : InvalidOperationException(message);

    public const string SignInHint = "Claude Code isn't signed in. Open a terminal, run claude, type /login and choose your Claude account.";

    private static readonly string[] CloudProviders = ["bedrock", "vertex", "foundry"];

    /// <summary>The first token of <c>claude --version</c>: "2.1.341 (Claude Code)" gives "2.1.341".</summary>
    public static string? ParseVersion(string stdout)
    {
        var first = stdout.Trim().Split(' ', 2)[0];
        return first.Length > 0 && char.IsDigit(first[0]) ? first : null;
    }

    /// <summary>Judge <c>claude auth status</c> output. Exit code 1 with JSON simply means signed out.</summary>
    public static ClaudeStatus ParseStatus(string stdout, string? version)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new ClaudeStatus("error", version, null, "Claude Code's sign-in status could not be read.");
        }

        var loggedIn = root.TryGetProperty("loggedIn", out var l) && l.ValueKind == JsonValueKind.True;
        var method = Str(root, "authMethod");
        var provider = Str(root, "apiProvider");
        var plan = Str(root, "subscriptionType");

        if (provider is not null && CloudProviders.Any(c => provider.Contains(c, StringComparison.OrdinalIgnoreCase)))
            return new ClaudeStatus("ready", version, provider, null);
        if (!loggedIn) return new ClaudeStatus("signedOut", version, null, null);
        if (string.Equals(method, "claude.ai", StringComparison.OrdinalIgnoreCase))
            return new ClaudeStatus("ready", version, plan, null);
        return new ClaudeStatus("apiAccount", version, null, method);
    }

    /// <summary>
    /// Judge one <c>claude -p --output-format json --json-schema</c> run. Returns the answer
    /// or throws an <see cref="InvalidOperationException"/> whose message the UI shows as is.
    /// </summary>
    public static ClaudeCodeReply ParseResult(int exitCode, string stdout, string stderr)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // An invalid flag or schema prints plain text on stderr and no JSON at all.
            var why = FirstLine(stderr) ?? FirstLine(stdout) ?? $"exit code {exitCode}";
            throw new InvalidOperationException($"Claude Code failed: {why}");
        }
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Claude Code answered in a shape this version of Counterpick does not read.");

        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        var text = Str(root, "result") ?? "";

        if (isError || exitCode != 0)
        {
            if (Str(root, "api_error") == "no_credential"
                || text.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)
                || text.Contains("could not be refreshed", StringComparison.OrdinalIgnoreCase))
                throw new NotSignedIn(SignInHint);
            if (text.Contains("another Claude Code process is refreshing", StringComparison.OrdinalIgnoreCase))
                throw new Transient("Claude Code was busy refreshing its sign-in. Try again in a moment.");
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(text) ? $"Claude Code failed (exit code {exitCode})." : $"Claude Code: {FirstLine(text)}");
        }

        if (!root.TryGetProperty("structured_output", out var answer) || answer.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Claude returned no answer. Try again.");

        string? model = null;
        if (root.TryGetProperty("modelUsage", out var usageByModel) && usageByModel.ValueKind == JsonValueKind.Object)
            model = usageByModel.EnumerateObject().Select(p => p.Name).FirstOrDefault();

        var trace = $"{model ?? "?"} took={Num(root, "duration_ms")}ms api={Num(root, "duration_api_ms")}ms turns={Num(root, "num_turns")}";
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            trace += $" in={Num(u, "input_tokens")} out={Num(u, "output_tokens")} " +
                     $"cacheRead={Num(u, "cache_read_input_tokens")} cacheWrite={Num(u, "cache_creation_input_tokens")}";
        if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number)
            trace += $" est=${cost.GetDouble():0.000}";

        return new ClaudeCodeReply(answer.GetRawText(), model, trace);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Num(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "?";

    private static string? FirstLine(string? s)
    {
        var line = s?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? null : line.Length > 300 ? line[..300] + "…" : line;
    }
}
