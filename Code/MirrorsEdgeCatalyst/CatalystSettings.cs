using Frostbite3.Base;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The settings and commands of the shared parts (Frostbite3.Base), by Catalyst's names. The base keeps the values and does the work;
/// the game names them, so they are what they were before the base was split off (2026-12-22), saved values and all.
/// </summary>
public static class CatalystSettings
{
	[ConVar( "mec_muscles", Help = "How strong the enemies' bodies are, 1 is Catalyst's own" )] public static float Muscles { get => FrostbiteBody.Strength; set => FrostbiteBody.Strength = value; }
	[ConVar( "mec_cloth", Saved = true )] public static bool Cloth { get => FrostbiteCloth.Enabled; set => FrostbiteCloth.Enabled = value; }
	[ConVar( "mec_cloth_wind", Saved = true )] public static float ClothWind { get => FrostbiteCloth.WindShare; set => FrostbiteCloth.WindShare = value; }
	[ConVar( "mec_texture_size", ConVarFlags.Saved, Help = "The longest side Catalyst's textures may have, 0 to go by the game's Texture Detail setting. Counts for what is loaded from then on." )]
	public static int TextureSize { get => TextureAssetLoader.LongestWanted; set => TextureAssetLoader.LongestWanted = value; }
	/// <summary>Draw sections with Catalyst's lifted shaders where they are ready (off: always the placeholder material).</summary>
	[ConVar( "mec_lifted_shaders", Saved = true )] public static bool LiftedShaders { get => LiftedMaterials.Enabled; set => LiftedMaterials.Enabled = value; }

	/// <summary>Compile many of the game's shaders at once (off: each by itself, for comparing the two).</summary>
	[ConVar( "mec_shader_packs", Help = "Compile many of Catalyst's shaders at once: the same pictures, sooner. Counts for shaders asked for from then on: set it before the city loads." )] public static bool ShaderPacksOn { get => FrostbiteShaders.Packs; set => FrostbiteShaders.Packs = value; }

	/// <summary>When the shader compile indicator is shown.</summary>
	[ConVar( "mec_shader_indicator", Saved = true, Help = "The shader compile indicator: 0 never, 1 while shaders really compile, 2 also while compiled ones are read back from disk" )]
	public static int ShaderIndicator { get => FrostbiteShaderCompileIndicator.Mode; set => FrostbiteShaderCompileIndicator.Mode = value; }

	[ConCmd( "mec_lift_clear" )] public static void LiftClear() => FrostbiteShaders.Clear();
	[ConCmd( "mec_lift" )] public static void Lift( string shaderAsset ) => FrostbiteShaders.Command( shaderAsset );
	[ConCmd( "mec_material_flags" )] public static void MaterialFlags() => LiftedMaterials.ReportFlags();
	[ConCmd( "mec_loaded" )] public static void Loaded() => LiftedMaterials.ReportLoaded();
	[ConCmd( "mec_shader_proof" )] public static void ShaderProof() => Frostbite3.Base.ShaderProof.Command();
	/// <summary>Every Catalyst sound together, after the game's mix (its own master Volume, 1 by default): for setting it against s&box's sounds.</summary>
	[ConVar( "mec_volume", Saved = true, Help = "Volume of all of Catalyst's sounds together, over the game's own mix: 1 is the game's" )]
	public static float Volume { get => SoundLevels.Master; set { SoundLevels.Master = value; FootstepLoader.Refresh(); } }
	/// <summary>The game's mix: where its HDR window stands now.</summary>
	[ConCmd( "mec_hdr" )] public static void Hdr() => Log.Info( Game.ActiveScene?.GetSystem<FrostbiteMix>()?.Status ?? "no scene" );
}
