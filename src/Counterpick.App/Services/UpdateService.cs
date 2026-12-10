using System.Diagnostics;
using System.IO;
using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace Counterpick.App.Services;

/// <summary>
/// Keeps the installed app current.
///
/// Velopack installs the app under %LOCALAPPDATA%\Counterpick and puts the shortcuts in
/// place; this class is the half that runs afterwards. It watches a release source and
/// when a newer version is there it downloads it in the background and offers a restart.
///
/// The source is normally this project's GitHub Releases page, so anyone who installed
/// from a download keeps updating from the same place with no account and no token. It
/// can equally be a folder - the one <c>tools/release.ps1</c> packs into - which is how a
/// release is tried before it is published. Either way it is baked into the build by the
/// release workflow (or script); <see cref="AppConfig.UpdateSource"/> overrides it per machine.
///
/// Fully automatic: it checks on startup and every half hour, downloads in the background,
/// and installs when the app is closed, so the next launch is the new version. It never
/// restarts on its own - that could land in the middle of a champ select - but Settings
/// offers a restart for anyone who wants the update straight away.
///
/// A build run from bin/ or from Visual Studio is not installed and cannot be updated in
/// place. It still reports its version, and says why the buttons are inert.
///
/// Your data is untouched by all of this: it lives in %APPDATA%, the install lives in
/// %LOCALAPPDATA%, and an update only swaps the second.
/// </summary>
public sealed class UpdateService
{
    private readonly AppConfig _config;
    private readonly Action<string, object?> _emit;
    private readonly object _gate = new();

    private UpdateManager? _manager;
    private UpdateInfo? _pending;
    private string _state = "idle";
    private string? _available;
    private int _progress;
    private string? _error;
    private DateTimeOffset? _checkedAt;
    private bool _busy;
    private bool _handedOver;

    public UpdateService(AppConfig config, Action<string, object?> emit)
    {
        _config = config;
        _emit = emit;
    }

    /// <summary>How often a running app looks for a release. GitHub allows 60 unauthenticated calls an hour.</summary>
    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Check shortly after startup, then every <see cref="PollEvery"/> for as long as the app
    /// runs. A build folder or a missing source stops after the first look.
    /// </summary>
    public void StartPolling()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            using var timer = new PeriodicTimer(PollEvery);
            do
            {
                await CheckAsync();
                if (Manager() is not { IsInstalled: true }) return;
            } while (await timer.WaitForNextTickAsync());
        });
    }

    /// <summary>
    /// Called as the app closes: a downloaded update is installed once this process has
    /// exited, silently and without relaunching. Nothing pending, nothing happens.
    /// </summary>
    public void ApplyOnExit()
    {
        UpdateInfo? info;
        lock (_gate)
        {
            info = _pending;
            if (_handedOver) return; // Restart already set the updater waiting.
        }
        if (info is null || Manager() is not { } mgr) return;
        try
        {
            Trace.Write("update", $"installing {info.TargetFullRelease.Version} on exit");
            mgr.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: true, restart: false);
        }
        catch (Exception ex)
        {
            // Still downloaded; the next run finds it again and tries on its next exit.
            Trace.Write("update", $"could not hand over to the updater: {ex.Message}");
        }
    }

    /// <summary>"1.2.3" from the assembly, without the +commit suffix the SDK appends.</summary>
    public static string Version { get; } = ResolveVersion();

    /// <summary>
    /// Where releases are read from. The release script bakes its output folder into the
    /// assembly; config.json can point somewhere else. Null when nothing was baked in.
    /// </summary>
    public string? Source =>
        string.IsNullOrWhiteSpace(_config.UpdateSource) ? BakedSource : _config.UpdateSource;

    private static string? BakedSource { get; } = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateSource")?.Value is { Length: > 0 } s ? s : null;

    /// <summary>True when running from a Velopack install rather than a build folder.</summary>
    public bool Installed => Manager()?.IsInstalled ?? false;

    /// <summary>Everything the Settings panel shows. Also the payload of every event.</summary>
    public object View()
    {
        lock (_gate)
        {
            return new
            {
                version = Version,
                installed = Installed,
                source = Source,
                state = _state,
                available = _available,
                progress = _progress,
                error = _error,
                checkedAt = _checkedAt?.ToString("o")
            };
        }
    }

    /// <summary>
    /// Look for a newer version and, when there is one, download it so a restart is all
    /// that is left. Safe to call repeatedly; a check already in flight is left alone.
    /// </summary>
    public async Task<object?> CheckAsync()
    {
        lock (_gate)
        {
            if (_busy) return View();
            _busy = true;
        }

        try
        {
            var mgr = Manager();
            if (mgr is null)
            {
                Set("error", error: Source is null
                    ? "This build has no update source. Pack it with tools/release.ps1."
                    : $"Release folder not found: {Source}");
                return View();
            }
            if (!mgr.IsInstalled)
            {
                Set("not-installed");
                return View();
            }

            Set("checking", error: null);
            var info = await mgr.CheckForUpdatesAsync();
            if (info is null)
            {
                Trace.Write("update", $"{Version} is current; nothing newer in {Source}");
                Set("up-to-date", available: null, checkedAt: DateTimeOffset.Now);
                return View();
            }

            var target = info.TargetFullRelease.Version.ToString();
            lock (_gate)
            {
                // Already downloaded on an earlier check: nothing new to fetch.
                if (_pending is not null && _pending.TargetFullRelease.Version.ToString() == target)
                {
                    _checkedAt = DateTimeOffset.Now;
                    return View();
                }
            }
            Trace.Write("update", $"{target} available in {Source}, downloading");
            Set("downloading", available: target, progress: 0, checkedAt: DateTimeOffset.Now);

            await mgr.DownloadUpdatesAsync(info, pct => Set("downloading", progress: pct));

            lock (_gate) _pending = info;
            Set("ready", progress: 100);
            Trace.Write("update", $"{target} downloaded, installs on exit");
            return View();
        }
        catch (Exception ex)
        {
            Trace.Write("update", $"check failed: {ex.GetType().Name}: {ex.Message}");
            Set("error", error: ex.Message, checkedAt: DateTimeOffset.Now);
            return View();
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    /// <summary>
    /// Set Update.exe waiting to swap the install and relaunch the app as soon as this
    /// process exits. The caller then closes the window normally, so the shutdown backup
    /// still runs - ApplyUpdatesAndRestart would end the process on the spot instead.
    /// </summary>
    public void Restart()
    {
        UpdateInfo? info;
        lock (_gate) info = _pending;
        if (info is null || Manager() is not { } mgr)
            throw new InvalidOperationException("No update has been downloaded yet.");
        Trace.Write("update", $"restarting into {info.TargetFullRelease.Version}");
        mgr.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: true, restart: true);
        lock (_gate) _handedOver = true;
    }

    /// <summary>True when the source is a GitHub repository rather than a folder or plain feed.</summary>
    public static bool IsGithub(string source) =>
        source.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase);

    private UpdateManager? Manager()
    {
        if (_manager is not null) return _manager;
        var source = Source;
        if (source is null) return null;

        // A GitHub repository is not a feed that can be read directly: the releases and
        // the assets hanging off them are resolved through the API, which is what
        // GithubSource does. No token, because the repository is public - unauthenticated
        // requests are capped at 60 an hour per IP, far more than a check on startup and
        // the occasional manual one. Pre-releases are skipped, so a draft or a release
        // marked pre is invisible until it is promoted.
        if (IsGithub(source))
        {
            _manager = new UpdateManager(new GithubSource(source, null, false));
            return _manager;
        }

        // A missing folder is not fatal - the drive may be unplugged, or nothing has been
        // packed yet - so report it rather than throw from a constructor.
        if (!source.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(source))
            return null;

        _manager = new UpdateManager(source);
        return _manager;
    }

    private void Set(string state, string? available = "\0", int? progress = null,
                     string? error = "\0", DateTimeOffset? checkedAt = null)
    {
        lock (_gate)
        {
            _state = state;
            if (available != "\0") _available = available;
            if (progress is { } p) _progress = p;
            if (error != "\0") _error = error;
            if (checkedAt is { } t) _checkedAt = t;
        }
        _emit("update.state", View());
    }

    private static string ResolveVersion()
    {
        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = informational.IndexOf('+');
        return plus < 0 ? informational : informational[..plus];
    }
}
