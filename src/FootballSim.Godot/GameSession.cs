using System;
using Godot;
using FootballSim;
using FootballSim.Presentation;
using FootballSim.Training;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Players;

namespace FootballSim.GodotClient;

/// <summary>
/// Cross-scene state: what the menu selected for the next match/training scene, plus the single-player career
/// the Career UI drives (plan stage W6). Godot's scene changes destroy the nodes, so the career and the pending
/// career match have to live here, exactly like <see cref="PendingMatch"/> does for quick matches.
/// </summary>
public static class GameSession
{
    public const string MainMenuScene = "res://MainMenu.tscn";
    public const string MatchScene = "res://MainMatchScene.tscn";
    public const string FreeTrainingScene = "res://FreeTrainingScene.tscn";
    public const string CareerEntryScene = "res://Career/CareerEntryScene.tscn";
    public const string CareerCreationScene = "res://Career/CareerCreationScene.tscn";
    public const string CareerHubScene = "res://Career/CareerHubScene.tscn";
    public const string ModelShowcaseScene = "res://Dev/ModelShowcaseScene.tscn";

    /// <summary>True when returning to the Main Menu should jump directly to the Match Setup screen.</summary>
    public static bool OpenMatchSetupOnMenuLoad { get; set; }

    /// <summary>True when returning to the Main Menu should jump directly to the Debug menu screen.</summary>
    public static bool OpenDebugMenuOnMenuLoad { get; set; }

    public static MatchSetupOptions PendingMatch { get; set; } = new();

    /// <summary>
    /// Optional club lineups and tactical profiles chosen on the Match Setup page, or null for the
    /// generic balanced HOME/AWAY quick match.
    /// </summary>
    public static QuickMatchTeamSetup? PendingQuickMatchTeams { get; set; }

    /// <summary>Pre-match kit selection mode for the Home side (defaults to Auto clash resolution).</summary>
    public static KitSelectionMode PendingHomeKitMode { get; set; } = KitSelectionMode.Auto;

    /// <summary>Pre-match kit selection mode for the Away side (defaults to Auto clash resolution).</summary>
    public static KitSelectionMode PendingAwayKitMode { get; set; } = KitSelectionMode.Auto;

    public static string PendingDrillId { get; set; } = FreeTrainingDrill.DrillId;

    /// <summary>
    /// Optional debug scenario key (from <see cref="FootballSim.Scenarios.DebugScenarios"/>) loaded by
    /// <see cref="MatchClientNode"/> instead of a standard 11v11 match. Null for normal matches.
    /// </summary>
    public static string? PendingScenarioKey { get; set; }

    /// <summary>Selected layout variation for <see cref="PendingScenarioKey"/>.</summary>
    public static int PendingScenarioVariant { get; set; }

    /// <summary>
    /// The career currently being played, or null when the player is in the quick-match/practice part of the
    /// game. The Career Hub, the live-match handoff and the autosave all read this one session.
    /// </summary>
    public static CareerSession? ActiveCareer { get; set; }

    /// <summary>
    /// The career match the match scene has to play (W7), or null for a quick match. The bridge setup already
    /// carries the engine configuration built from both world squads, the human lock and the shirt mapping.
    /// </summary>
    public static WorldMatchSetup? PendingCareerMatch { get; set; }

    /// <summary>The match the career scene last played, as a one-line summary for the hub.</summary>
    public static string LastCareerMatchSummary { get; set; } = string.Empty;

    /// <summary>
    /// The latest <see cref="CareerAdvanceResult"/> produced while transitioning back to the Career Hub
    /// (for example after finishing a live match), consumed once by <see cref="CareerHubNode"/>.
    /// </summary>
    public static CareerAdvanceResult? LastCareerAdvanceEvent { get; set; }

    /// <summary>True when a career is loaded (the main menu shows it as the continue target).</summary>
    public static bool HasActiveCareer => ActiveCareer is not null;

    /// <summary>Clears every career reference (used when a career ends or is abandoned).</summary>
    public static void ClearCareer()
    {
        ActiveCareer = null;
        PendingCareerMatch = null;
        PendingHomeKitMode = KitSelectionMode.Auto;
        PendingAwayKitMode = KitSelectionMode.Auto;
        LastCareerMatchSummary = string.Empty;
        LastCareerAdvanceEvent = null;
    }

    public static void ReturnToMainMenu(Godot.SceneTree tree) =>
        tree.ChangeSceneToFile(MainMenuScene);

    /// <summary>Returns to the Main Menu and opens the Debug &amp; Diagnostics page directly.</summary>
    public static void ReturnToDebugMenu(Godot.SceneTree tree)
    {
        OpenDebugMenuOnMenuLoad = true;
        tree.ChangeSceneToFile(MainMenuScene);
    }

    /// <summary>Goes back to the career hub (or the career entry screen when no career is loaded).</summary>
    public static void ReturnToCareerHub(Godot.SceneTree tree) =>
        tree.ChangeSceneToFile(HasActiveCareer ? CareerHubScene : CareerEntryScene);

    // ---------------------------------------------------------------------------------------------
    // Dev-only boot hooks for the W7 scene smoke check.
    //
    // A 3D match scene cannot be scene-changed into headlessly (and a boot scene changing into it stalls
    // the renderer setup), so the gate launches MainMatchScene.tscn directly with a user argument and lets
    // the scene configure itself. No game menu ever sets these flags.
    // ---------------------------------------------------------------------------------------------

    /// <summary>True when the process was launched with <c>--boot-quick-match</c> (dev smoke check).</summary>
    public static bool DevBootQuickMatch { get; private set; }

    /// <summary>True when the process was launched with <c>--boot-career-match</c> (dev smoke check).</summary>
    public static bool DevBootCareerMatch { get; private set; }

    /// <summary>
    /// Applies the dev boot user arguments (called once by the match scene). With no arguments this is a
    /// no-op, so a normal launch is unaffected.
    /// </summary>
    /// <param name="carry">Error text when the dev career setup failed, otherwise empty.</param>
    /// <returns>True when a dev boot mode was requested.</returns>
    public static bool ApplyDevBootArgs(out string error)
    {
        error = string.Empty;
        string[] args = OS.GetCmdlineUserArgs();
        for (int index = 0; index < args.Length; index++)
        {
            if (args[index] == "--boot-quick-match") DevBootQuickMatch = true;
            if (args[index] == "--boot-career-match") DevBootCareerMatch = true;
            if (args[index] == "--scenario" && index + 1 < args.Length)
            {
                PendingScenarioKey = args[index + 1];
                if (index + 2 < args.Length && int.TryParse(args[index + 2], out int variant))
                    PendingScenarioVariant = variant;
                else
                    PendingScenarioVariant = 0;
            }
        }

        if (DevBootQuickMatch && !DevBootCareerMatch)
        {
            PendingCareerMatch = null;
            PendingQuickMatchTeams = null;
            PendingHomeKitMode = KitSelectionMode.Auto;
            PendingAwayKitMode = KitSelectionMode.Auto;
            PendingMatch = new MatchSetupOptions
            {
                HumanPlayerId = MatchPositions.DefaultPlayerId,
                HalfDurationSeconds = 20f,
                Seed = 20260818UL
            };
            return true;
        }

        if (!DevBootCareerMatch) return false;

        PendingQuickMatchTeams = null;

        try
        {
            var config = new CareerConfig
            {
                WorldSeed = 20261127UL,
                FirstName = "Boot",
                LastName = "Match",
                StartingAge = 17,
                Backstory = BackstoryKind.LocalClubYouth
            };

            CareerSession career = CareerSession.StartNewCareer(config);
            ActiveCareer = career;

            CareerAdvanceResult matchday = career.AdvanceToNextEventOrMatchday();
            for (int step = 0; step < 40 && matchday.Kind != CareerEventKind.HumanMatchday; step++)
            {
                if (matchday.Kind == CareerEventKind.InboxAction && matchday.Message is { } message)
                {
                    career.RespondToOffer(message.Id, accept: false);
                }

                matchday = career.AdvanceToNextEventOrMatchday();
            }

            if (matchday.Kind != CareerEventKind.HumanMatchday)
            {
                error = $"the dev career never reached a matchday (stopped at {matchday.Kind})";
                return true;
            }

            PendingCareerMatch = career.PrepareHumanLiveMatchSetup(
                halfDurationSeconds: 20f);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            System.IO.IOException or FootballSim.World.Data.WorldPackException)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
            return true;
        }
    }
}
