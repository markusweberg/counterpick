using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Counterpick.App.Services;

/// <summary>A champion already on the board, with the role it is believed to play.</summary>
/// <param name="Guessed">
/// The role is the app's inference from play rates and not yet settled. False when the
/// client, the player or the running game fixed it.
/// </param>
public sealed record PickInfo(string ChampionKey, string Name, string Role, bool Guessed = false);

/// <summary>The draft as the model should see it.</summary>
public sealed record DraftContext(
    string Role,
    PickInfo? LaneOpponent,
    IReadOnlyList<PickInfo> EnemyPicks,
    IReadOnlyList<PickInfo> AllyPicks,
    int EnemyPicksRemaining,
    IReadOnlyList<string> Bans);

/// <summary>One champion from your pool, with everything you have learned about this matchup.</summary>
public sealed record Candidate(
    string ChampionKey,
    string Name,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Notes,
    int Wins,
    int Losses);

/// <summary>The last successful call for one task ("shortlist" or "brief"), for Settings.</summary>
public sealed record TaskRun(string Model, long Ms, DateTimeOffset At);

/// <summary>Mirrors Recommendation in types.ts, minus the brief, which is a separate call.</summary>
public sealed record ShortlistEntry(string ChampionKey, int Score, string Verdict, string Why, List<string> Hints);

/// <summary>
/// The ranked pool, plus the best picks in the role from the whole roster. Enemy roles
/// are the app's business (see RoleInference), not the model's.
/// </summary>
/// <param name="OpenPicks">
/// Scored on the same 0-100 scale as <paramref name="Recommendations"/>, so the gap
/// between the best champion the player plays and the best champion on the board is
/// readable at a glance. Empty when no open field was offered.
/// </param>
public sealed record ShortlistResult(List<ShortlistEntry> Recommendations, List<ShortlistEntry> OpenPicks);

public sealed record LaneBeat(string Mark, string Text);
public sealed record SetupDto(string Keystone, string Secondary, string Summoners, string First);

/// <summary>Mirrors Brief in types.ts exactly, so the response drops straight into the view.</summary>
public sealed record BriefDto(
    string Headline,
    List<LaneBeat> Lane,
    List<string> YouKill,
    List<string> TheyKill,
    string Jungle,
    string Comp,
    SetupDto Setup,
    string SetupNote);

/// <summary>
/// The two calls to Claude, kept separate because they have different latency budgets.
///
/// The shortlist has to come back inside a pick timer, so it runs on the faster model at
/// low effort and says one line per champion. The brief is read on the loading screen
/// and can take its time on the stronger model.
///
/// What makes either call yours rather than a generic site is the notes: every saved
/// lesson for a matchup goes into the prompt, and the model is told to treat them as
/// the player's own words.
/// </summary>
public sealed class ClaudeClient
{
    private readonly AppConfig _config;
    private readonly ClaudeCode _cli;

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    /// <summary>The shortlist has to land inside a 27-second pick timer; Sonnet took about 11 s in testing.</summary>
    private static readonly TimeSpan ShortlistTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Opus took about 32 s for a brief in testing; read on the loading screen, so it can wait.</summary>
    private static readonly TimeSpan BriefTimeout = TimeSpan.FromSeconds(120);

    public ClaudeClient(AppConfig config, ClaudeCode cli)
    {
        _config = config;
        _cli = cli;
    }

    /// <summary>
    /// The model settings Counterpick offers: a family, which Claude Code runs on its newest
    /// model. A full model id in the config instead pins that exact model.
    /// </summary>
    public static readonly string[] Families = ["opus", "sonnet", "haiku", "fable"];

    private readonly ConcurrentDictionary<string, TaskRun> _lastRuns = new();

    /// <summary>Which model each task last ran on and how long it took, this session.</summary>
    public IReadOnlyDictionary<string, TaskRun> LastRuns => _lastRuns;

    /// <summary>
    /// Rank the whole pool against the current draft, and the open field alongside it.
    /// Fast path.
    /// </summary>
    /// <param name="openPool">
    /// Champions played in the role this patch, pool or not (see <see cref="OpenPool"/>).
    /// Both answers come from one call on purpose: asked together the scores are
    /// calibrated against each other, which is the whole point of showing them side by
    /// side, and it costs one round trip rather than two under a pick timer. Pass an
    /// empty list to skip the open picks.
    /// </param>
    public async Task<ShortlistResult> ShortlistAsync(DraftContext draft, IReadOnlyList<Candidate> pool,
                                                      IReadOnlyList<OpenCandidate> openPool,
                                                      CancellationToken ct = default)
    {
        if (pool.Count == 0) throw new InvalidOperationException("Your pool is empty. Add champions under Settings.");

        var context = JsonSerializer.Serialize(new { draft, pool, openPool }, Wire);
        var text = await Complete(_config.ShortlistModel, "low", "shortlist", ShortlistTimeout, ShortlistSystem, ShortlistSchema,
            $"Rank my pool for this draft. Score and explain every champion in `pool`, then name the best picks in `openPool`.\n\n```json\n{context}\n```", ct);

        var parsed = JsonSerializer.Deserialize<ShortlistResponse>(text, Wire)
                     ?? throw new InvalidOperationException("Claude returned an empty shortlist.");

        // Keep the contract honest even if the model drops or invents a champion.
        var allowed = pool.Select(p => p.ChampionKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = Clean(parsed.Recommendations, allowed);

        if (list.Count == 0) throw new InvalidOperationException("Claude's shortlist matched none of your pool.");

        // The open picks are a bonus, not the answer: anything outside the offered field
        // is dropped and the shortlist still stands on its own.
        var open = Clean(parsed.OpenPicks, openPool.Select(c => c.ChampionKey).ToHashSet(StringComparer.OrdinalIgnoreCase))
            .Take(3)
            .ToList();

        return new ShortlistResult(list, open);
    }

    /// <summary>Drop what was never offered, clamp the score, agree the verdict, trim the hints.</summary>
    private static List<ShortlistEntry> Clean(List<ShortlistEntry>? entries, HashSet<string> allowed) =>
        (entries ?? [])
        .Where(r => allowed.Contains(r.ChampionKey))
        .GroupBy(r => r.ChampionKey, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First())
        .Select(r => r with
        {
            Score = Math.Clamp(r.Score, 0, 100),
            Verdict = NormaliseVerdict(r.Verdict),
            Hints = r.Hints.Take(3).ToList()
        })
        .OrderByDescending(r => r.Score)
        .ToList();

    /// <summary>The full matchup brief for one champion into one opponent. Slow path.</summary>
    public async Task<BriefDto> BriefAsync(DraftContext draft, Candidate me, PickInfo opponent,
                                           CancellationToken ct = default)
    {
        var context = JsonSerializer.Serialize(new { draft, me, opponent }, Wire);
        var text = await Complete(_config.Model, "medium", "brief", BriefTimeout, BriefSystem, BriefSchema,
            $"Write the brief for {me.Name} into {opponent.Name} in {draft.Role}.\n\n```json\n{context}\n```", ct);

        return JsonSerializer.Deserialize<BriefDto>(text, Wire)
               ?? throw new InvalidOperationException("Claude returned an empty brief.");
    }

    private async Task<string> Complete(string model, string effort, string promptName, TimeSpan timeout,
                                        string system, string schemaJson, string user, CancellationToken ct)
    {
        // Minified so the schema is one short command-line argument.
        var schema = JsonSerializer.Serialize(JsonDocument.Parse(schemaJson).RootElement);
        var clock = Stopwatch.StartNew();
        var reply = await _cli.AskAsync(model, effort, promptName, system, schema, user, timeout, ct);
        _lastRuns[promptName] = new TaskRun(reply.Model ?? model, clock.ElapsedMilliseconds, DateTimeOffset.Now);
        Trace.Write("claude", reply.Trace);
        return reply.Json;
    }

    private static string NormaliseVerdict(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "favorable" or "favourable" => "Favorable",
        "even" => "Even",
        "difficult" => "Difficult",
        "losing" => "Losing",
        _ => "Even"
    };

    private sealed record ShortlistResponse(List<ShortlistEntry> Recommendations, List<ShortlistEntry>? OpenPicks);

    // ── prompts ──────────────────────────────────────────────────────────

    private const string Persona = """
        You are a League of Legends draft coach working for one specific player on the
        current live patch of Summoner's Rift. You know every champion's kit, cooldowns,
        power spikes, and the standard runes and item paths. You speak plainly, name
        abilities by letter (Q, W, E, R), and never pad.

        The player has saved notes on matchups. Those notes are their own hard-won lessons
        and outrank your general knowledge: build on them, quote the lesson back when it
        is relevant, and never contradict one without saying why. A matchup with notes is
        a matchup this player has actually played; weight the win-loss record accordingly.

        Roles are Top, Jungle, Mid, Bot, Support. `laneOpponent` is the enemy champion in
        the player's role, if known. `enemyPicksRemaining` is how many enemy champions are
        still hidden - when it is not zero, say what their remaining pick could change.

        The League client does not reveal which enemy plays where, so the app places each
        enemy pick from how often that champion is played in each role. An enemy pick with
        `guessed` true is such a placement and may be wrong: treat it as the working
        assumption, and if the rest of their picks make another arrangement clearly more
        likely, say so in one clause. A pick with `guessed` false was fixed by the client,
        the player or the running game. A role of "?" is not placed yet.
        """;

    private const string ShortlistSystem = Persona + """

        Task: rank the player's champion pool for the current draft. This is read during
        the pick timer, so every field is short.

        Score 0-100 for how well the champion fits this exact draft. Judge the whole
        enemy comp: what they want to do, what they struggle against, and what this
        champion brings into that. The lane matchup is the single heaviest factor but not
        the majority of the score; a good lane into a comp this champion cannot fight
        later should score below an even lane into a comp it beats. Then weigh the enemy
        jungler, the fit with allied picks, and what the hidden enemy picks could still do.
        Verdict is one of Favorable, Even, Difficult, Losing and must agree with the score.
        `why` is one sentence the player reads in two seconds: lead with the comp reason,
        then the lane. `hints` are two or three fragments, each under ten words.

        Include every champion in `pool` exactly once, using its `championKey` verbatim.

        Score against `laneOpponent` when it is given. When it is null nobody on the enemy
        side has been placed in the player's role yet: score on the team fit and on what
        the hidden picks could be, and say so in `why`.

        Then fill `openPicks`: the three strongest picks for this draft from `openPool`,
        ignoring the player's pool entirely. This answers the other question - what the
        draft is asking for, whether or not the player plays it - so judge it on the draft
        alone: the lane, the enemy comp, and what the allied picks still lack (frontline,
        engage, disengage, waveclear, a damage type their comp is missing). Score on the
        same 0-100 scale as the pool, so the gap between the best champion the player
        plays and the best champion on the board is honest; when it is small, say so.
        `why` is one sentence, `hints` two fragments.

        `openPool` is what is played in that role on this patch: `playRate` is its share
        of games there, low meaning off-meta, and `inPool` marks the ones the player
        already plays. Name an `inPool` champion when it really is one of the three best -
        agreeing with the shortlist is a useful answer. Use `championKey` verbatim and
        never a champion outside `openPool`. If `openPool` is empty, return an empty array.
        """;

    private const string BriefSystem = Persona + """

        Task: write the matchup brief the player reads on the loading screen after
        locking in. It has to be concrete enough to act on in the first ten minutes.

        Fields:
        - headline: two sentences. The single most important thing about this game.
        - lane: four to six beats in game order. `mark` is a point in the game ("Lv 1-2",
          "Lv 6", "Bleed", "1st back"), `text` is one or two sentences. Wrap the one
          phrase to remember in <strong></strong>; no other HTML.
        - youKill / theyKill: two to four short conditions each, the windows in which
          each side wins a fight.
        - jungle: how the enemy jungler changes this lane - clear timings, where to ward,
          whether to fight or back off when they show. If their jungler is unknown, say
          what to assume. May use <strong>.
        - comp: the player's job in the allied team comp and what not to do. May use <strong>.
        - setup: keystone, secondary tree summary, summoner spells, first major item.
        - setupNote: one sentence on the setup choice that could reasonably go the other way.

        If the player has notes on this matchup, at least one beat or kill window must
        fold in what they wrote.
        """;

    // ── schemas ──────────────────────────────────────────────────────────

    private const string ShortlistSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["recommendations", "openPicks"],
          "properties": {
            "recommendations": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["championKey", "score", "verdict", "why", "hints"],
                "properties": {
                  "championKey": { "type": "string" },
                  "score": { "type": "integer" },
                  "verdict": { "type": "string", "enum": ["Favorable", "Even", "Difficult", "Losing"] },
                  "why": { "type": "string" },
                  "hints": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "openPicks": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["championKey", "score", "verdict", "why", "hints"],
                "properties": {
                  "championKey": { "type": "string" },
                  "score": { "type": "integer" },
                  "verdict": { "type": "string", "enum": ["Favorable", "Even", "Difficult", "Losing"] },
                  "why": { "type": "string" },
                  "hints": { "type": "array", "items": { "type": "string" } }
                }
              }
            }
          }
        }
        """;

    private const string BriefSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["headline", "lane", "youKill", "theyKill", "jungle", "comp", "setup", "setupNote"],
          "properties": {
            "headline": { "type": "string" },
            "lane": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["mark", "text"],
                "properties": { "mark": { "type": "string" }, "text": { "type": "string" } }
              }
            },
            "youKill": { "type": "array", "items": { "type": "string" } },
            "theyKill": { "type": "array", "items": { "type": "string" } },
            "jungle": { "type": "string" },
            "comp": { "type": "string" },
            "setup": {
              "type": "object",
              "additionalProperties": false,
              "required": ["keystone", "secondary", "summoners", "first"],
              "properties": {
                "keystone": { "type": "string" },
                "secondary": { "type": "string" },
                "summoners": { "type": "string" },
                "first": { "type": "string" }
              }
            },
            "setupNote": { "type": "string" }
          }
        }
        """;
}
