namespace Frostbite3.Base;

/// <summary>
/// The user's own trims, on top of the game's mix (<see cref="FrostbiteMix"/>), which makes things as loud as the game does: 1 is the game's
/// own. The game names the setting (Catalyst: mec_ambience_volume, in CatalystAmbience).
/// </summary>
public static class SoundLevels
{
	/// <summary>The ambience's beds, spots and far-off sounds: 1 is as the game mixes them, 0 none.</summary>
	public static float Ambience { get; set; } = 1;
	/// <summary>
	/// Every sound of the mount together, after the game's mix: the game's own master Volume (Settings/Profile/OptionAudioVolume, 1 unless the
	/// player moves it). For setting the game's sounds against s&box's own; the balance among the game's sounds stays as the game has it, and the
	/// HDR window does not see it. Linear here: how the game's slider maps to a gain is not read.
	/// </summary>
	public static float Master { get; set; } = 1;
}
