using System;
using FootballSim.Locomotion;
using FootballSim.Presentation;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// Presentation-only metadata for one footballer's visual rig (kits, surname, number, and V3/V4
/// appearance/height hooks). Never feeds back into simulation physics, AI, or RNG.
/// </summary>
public readonly record struct PlayerVisualDescriptor(
    int VisualSeed,
    string Surname,
    int ShirtNumber,
    bool IsCaptain,
    int Age,
    float HeightMeters,
    float Strength01,
    float Agility01,
    PlayerAppearanceProfile? AppearanceOverride = null)
{
    /// <summary>Default height matching <c>FootballerState.PlayerHeight</c> when no player attribute height is provided.</summary>
    public const float DefaultHeightMeters = 1.82f;

    /// <summary>
    /// Builds a presentation descriptor from authoritative <see cref="FootballerState"/> plus optional
    /// world/career identity metadata.
    /// </summary>
    public static PlayerVisualDescriptor FromState(
        FootballerState player,
        string? surname = null,
        int? externalId = null,
        bool isCaptain = false,
        int age = 24,
        float? heightMeters = null,
        PlayerAppearanceProfile? appearanceOverride = null)
    {
        ArgumentNullException.ThrowIfNull(player);

        float agility01 = Math.Clamp((player.Attributes.AgilityTurnRate - 6.0f) / 7.0f, 0f, 1f);
        float strength01 = Math.Clamp(player.Attributes.Strength01, 0f, 1f);
        float resolvedHeight = heightMeters is > 0.5f
            ? heightMeters.Value
            : (player.Attributes.HeightMeters > 0.5f ? player.Attributes.HeightMeters : DefaultHeightMeters);

        return new PlayerVisualDescriptor(
            VisualSeed: externalId ?? player.Id,
            Surname: NormalizeSurname(surname),
            ShirtNumber: player.ShirtNumber,
            IsCaptain: isCaptain,
            Age: Math.Clamp(age, 16, 45),
            HeightMeters: resolvedHeight,
            Strength01: strength01,
            Agility01: agility01,
            AppearanceOverride: appearanceOverride);
    }

    /// <summary>Normalizes a raw surname to clean uppercase ASCII for jersey back-printing.</summary>
    public static string NormalizeSurname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        int lastSpace = trimmed.LastIndexOf(' ');
        if (lastSpace >= 0 && lastSpace + 1 < trimmed.Length)
            trimmed = trimmed[(lastSpace + 1)..];
        return trimmed.ToUpperInvariant();
    }
}
