using System.Diagnostics;
using System.IO;
using System.Text;

namespace Counterpick.App.Services;

/// <summary>
/// Runs the player's own installed, signed-in Claude Code CLI. Every Claude call
/// Counterpick makes goes through here.
///
/// Counterpick never signs anyone in and never sees a credential: login, plan and usage
/// limits are between the player and Anthropic, through the unmodified claude.exe.
/// So this class never reads ~/.claude, never sets or passes a token, and never bundles
/// or patches the binary. See docs/CLAUDE-CODE-MIGRATION.md for why.
/// </summary>
public sealed class ClaudeCode
{
    private readonly AppConfig _config;
    private ClaudeStatus? _status;
    private readonly SemaphoreSlim _statusGate = new(1, 1);

    public ClaudeCode(AppConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// A folder of Counterpick's own. claude -p runs project hooks and MCP servers from its
    /// working folder even when nobody trusted it, so it must never be the player's Documents.
    /// </summary>
    private static string Home => Path.Combine(AppPaths.Root, "claude");
    private static string WorkDir => Path.Combine(Home, "cwd");

    // ── status ───────────────────────────────────────────────────────────

    /// <summary>
    /// Installed, signed in, and with which kind of account. Cached until <paramref name="refresh"/>
    /// or a call fails on sign-in. Costs the player nothing: no model is called.
    /// </summary>
    public async Task<ClaudeStatus> StatusAsync(bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && _status is not null) return _status;
        await _statusGate.WaitAsync(ct);
        try
        {
            if (!refresh && _status is not null) return _status;
            _status = await CheckAsync(ct);
            Trace.Write("claude", $"status {_status.State}, version {_status.Version ?? "?"}, plan {_status.Plan ?? "-"}" +
                                  (_status.Detail is null ? "" : $", {_status.Detail}"));
            return _status;
        }
        finally
        {
            _statusGate.Release();
        }
    }

    private async Task<ClaudeStatus> CheckAsync(CancellationToken ct)
    {
        var exe = Locate();
        if (exe is null) return new ClaudeStatus("missing", null, null, null);
        try
        {
            var version = await RunAsync(exe, ["--version"], null, TimeSpan.FromSeconds(20), ct);
            var status = await RunAsync(exe, ["auth", "status"], null, TimeSpan.FromSeconds(20), ct);
            return ClaudeCodeOutput.ParseStatus(status.Stdout, ClaudeCodeOutput.ParseVersion(version.Stdout));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ClaudeStatus("error", null, null, ex.Message);
        }
    }

    // ── calls ────────────────────────────────────────────────────────────

    /// <summary>
    /// One prompt, one schema-checked JSON answer. The system prompt goes in a file and the
    /// user turn on stdin: the draft stays out of the process list and off the command line.
    /// </summary>
    public async Task<ClaudeCodeReply> AskAsync(string model, string effort, string promptName, string system,
                                                string schemaJson, string user, TimeSpan timeout,
                                                CancellationToken ct = default)
    {
        var exe = Locate() ?? throw new InvalidOperationException(
            "Claude Code isn't installed. Install it from Anthropic, sign in once, then press Check again in Settings.");

        var systemFile = WritePrompt(promptName, system);
        string[] args =
        [
            "-p",
            "--output-format", "json",
            "--json-schema", schemaJson,
            "--model", model,
            "--effort", effort,
            "--system-prompt-file", systemFile,
            "--tools", "",
            "--no-session-persistence",
            "--setting-sources", "user"
        ];

        for (var attempt = 1; ; attempt++)
        {
            var run = await RunAsync(exe, args, user, timeout, ct);
            try
            {
                return ClaudeCodeOutput.ParseResult(run.ExitCode, run.Stdout, run.Stderr);
            }
            catch (ClaudeCodeOutput.Transient) when (attempt == 1)
            {
                // Two calls overlapping (shortlist and brief) can race on refreshing the login.
                Trace.Write("claude", "sign-in refresh was busy, retrying once");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (ClaudeCodeOutput.NotSignedIn)
            {
                _status = null; // Settings and the draft screen re-check on the next look.
                throw;
            }
        }
    }

    private static string WritePrompt(string name, string text)
    {
        Directory.CreateDirectory(Home);
        var path = Path.Combine(Home, $"{name}.md");
        // Written only when it changed, which after the first call of a run is never.
        if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
        return path;
    }

    // ── process ──────────────────────────────────────────────────────────

    private sealed record Run(int ExitCode, string Stdout, string Stderr);

    private static async Task<Run> RunAsync(Launch exe, IReadOnlyList<string> args, string? stdin,
                                            TimeSpan timeout, CancellationToken ct)
    {
        Directory.CreateDirectory(WorkDir);
        var psi = new ProcessStartInfo(exe.File)
        {
            WorkingDirectory = WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var a in exe.Prefix) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        CleanEnvironment(psi.Environment);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Claude Code could not be started.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = process.StandardError.ReadToEndAsync(limit.Token);
            if (stdin is not null) await process.StandardInput.WriteAsync(stdin.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            return new Run(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            // A cancelled HTTP call just drops; a cancelled process keeps running unless killed.
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Claude took longer than {timeout.TotalSeconds:0} seconds. Try again.");
        }
    }

    /// <summary>
    /// The player's real Claude Code state, nothing inherited. An ANTHROPIC_API_KEY always
    /// wins over the plan sign-in in -p mode, and a parent such as the Claude desktop app
    /// can lend its own connection, so ANTHROPIC_* and CLAUDE* go. What an employer sets up
    /// to route Claude Code through a cloud provider stays.
    /// </summary>
    internal static void CleanEnvironment(IDictionary<string, string?> env)
    {
        foreach (var name in env.Keys.ToList())
        {
            var keep = name.StartsWith("CLAUDE_CODE_USE_", StringComparison.OrdinalIgnoreCase)
                       || name.StartsWith("ANTHROPIC_VERTEX_", StringComparison.OrdinalIgnoreCase)
                       || name.StartsWith("ANTHROPIC_BEDROCK_", StringComparison.OrdinalIgnoreCase)
                       || name.StartsWith("ANTHROPIC_FOUNDRY_", StringComparison.OrdinalIgnoreCase)
                       || name.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase);
            var claudeish = name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase);
            if (claudeish && !keep) env.Remove(name);
        }
    }

    // ── finding claude.exe ───────────────────────────────────────────────

    /// <summary>What to start: the native exe, or node with an npm install's cli.js.</summary>
    private sealed record Launch(string File, string[] Prefix);

    /// <summary>
    /// The config override, then PATH, then the native installer's folder, then an npm
    /// global install. A .cmd shim is never started directly: cmd.exe would re-parse the
    /// schema's quotes.
    /// </summary>
    private Launch? Locate()
    {
        if (!string.IsNullOrWhiteSpace(_config.ClaudePath) && File.Exists(_config.ClaudePath))
            return new Launch(_config.ClaudePath, []);

        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in path)
        {
            var exe = SafeCombine(dir, "claude.exe");
            if (exe is not null && File.Exists(exe)) return new Launch(exe, []);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var native = Path.Combine(home, ".local", "bin", "claude.exe");
        if (File.Exists(native)) return new Launch(native, []);

        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        var cli = Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "cli.js");
        if (File.Exists(cli))
        {
            var node = path.Select(d => SafeCombine(d, "node.exe")).FirstOrDefault(f => f is not null && File.Exists(f));
            if (node is not null) return new Launch(node, [cli]);
        }
        return null;
    }

    private static string? SafeCombine(string dir, string file)
    {
        try { return Path.Combine(dir.Trim('"'), file); }
        catch (ArgumentException) { return null; }
    }
}
