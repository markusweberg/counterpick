using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Counterpick.App.Services;

/// <summary>
/// User settings, stored as JSON in %APPDATA%\Counterpick\config.json.
/// </summary>
public sealed class AppConfig
{
    /// <summary>
    /// Where claude.exe is, when it is not on PATH or in the native installer's folder.
    /// Empty means look for it (see <see cref="ClaudeCode"/>). Also how tests point at a fake.
    /// </summary>
    public string? ClaudePath { get; set; }

    /// <summary>
    /// Settings an API-key build wrote: ApiKeyProtected, the plain ApiKey before that, and
    /// WorkspaceId. Counterpick runs the player's own Claude Code now and holds no key, so
    /// <see cref="Load"/> rewrites the file without them rather than leave a dead key on disk.
    /// </summary>
    private static readonly string[] Retired = ["ApiKeyProtected", "ApiKey", "WorkspaceId"];

    /// <summary>True for the run in which <see cref="Load"/> removed a stored API key.</summary>
    [JsonIgnore]
    public bool KeyRetired { get; private set; }

    private bool _migrated;

    /// <summary>
    /// Model for the full matchup brief. Read on the loading screen, so it can afford the
    /// stronger model's extra seconds. A family ("opus") runs on its newest model; a full
    /// id pins one. See <see cref="ClaudeClient.Families"/>.
    /// </summary>
    public string Model { get; set; } = "opus";

    /// <summary>
    /// Model for the ranked shortlist during pick phase, where the whole answer has to
    /// land inside a 27-second timer. Sonnet is the latency choice.
    /// </summary>
    public string ShortlistModel { get; set; } = "sonnet";

    /// <summary>
    /// Whether the pool is ranked during pick phase at all. Off saves every shortlist call
    /// for a player who already knows what they will pick; the brief is still written.
    /// </summary>
    public bool ShortlistEnabled { get; set; } = true;

    /// <summary>The role you queue for. Drives which enemy pick counts as your lane opponent.</summary>
    public string PrimaryRole { get; set; } = "Top";

    /// <summary>Data Dragon patch the cached art belongs to. Empty means "fetch latest".</summary>
    public string? DataDragonVersion { get; set; }

    /// <summary>
    /// Folder (or URL) the installed app checks for newer versions. Empty means the one
    /// baked in by tools/release.ps1; set it to move releases without repacking.
    /// </summary>
    public string? UpdateSource { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static AppConfig Load()
    {
        AppPaths.EnsureCreated();
        if (!File.Exists(AppPaths.ConfigFile))
        {
            var fresh = new AppConfig();
            fresh.Save();
            return fresh;
        }

        try
        {
            var text = File.ReadAllText(AppPaths.ConfigFile);
            var config = JsonSerializer.Deserialize<AppConfig>(text, Json) ?? new AppConfig();
            if (JsonNode.Parse(text) is JsonObject raw && Retired.Any(raw.ContainsKey))
            {
                config.KeyRetired = raw.ContainsKey("ApiKeyProtected") || raw.ContainsKey("ApiKey");
                config._migrated = true;
            }
            // Older builds stored exact ids from a fixed list. Those become their family, so
            // they follow new releases like a fresh install; a hand-typed id stays pinned.
            config.Model = config.ToFamily(config.Model);
            config.ShortlistModel = config.ToFamily(config.ShortlistModel);
            // Unknown properties are skipped on read, so saving drops the retired ones.
            if (config._migrated) config.Save();
            return config;
        }
        catch (JsonException)
        {
            // A hand-edited config that no longer parses should not stop the app from
            // starting. Keep the broken file so the user can see what happened.
            var broken = AppPaths.ConfigFile + ".broken";
            File.Copy(AppPaths.ConfigFile, broken, overwrite: true);
            return new AppConfig();
        }
    }

    private string ToFamily(string model)
    {
        var family = model switch
        {
            "claude-opus-5" => "opus",
            "claude-sonnet-5" => "sonnet",
            "claude-haiku-4-5" => "haiku",
            _ => null
        };
        if (family is null) return model;
        _migrated = true;
        return family;
    }

    public void Save()
    {
        AppPaths.EnsureCreated();
        File.WriteAllText(AppPaths.ConfigFile, JsonSerializer.Serialize(this, Json));
    }
}
