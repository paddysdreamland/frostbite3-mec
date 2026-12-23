using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Puts Catalyst's lifted materials on renderers as their shaders finish compiling, in any scene: a spawned prop, a model
/// opened in the editor. The city's CatalystLevel does the same, for scenes made before this system existed (a hotload).
/// </summary>
[Alias( "Catalyst.LiftedMaterialSystem", "Frostbite3.MirrorsEdgeCatalyst.LiftedMaterialSystem" )]
public sealed class LiftedMaterialSystem : GameObjectSystem
{
	/// <summary>What the shaders take for a light of 1 in the game's units, where nobody says otherwise (LiftContext.GlowAsDrawn).</summary>
	const float Unit = 0.0262f;
	public LiftedMaterialSystem( Scene scene ) : base( scene )
	{
		// In a view without an exposure of its own, what glows the same whatever the exposure (an Echo, a screen) is as bright as it
		// was drawn: the units of light taken back out. The city puts its own numbers over these.
		scene.RenderAttributes.Set( "CatalystUnit", Unit ); scene.RenderAttributes.Set( "CatalystUsualExposure", Unit );
		Listen( Stage.FinishUpdate, 0, Tick, "Catalyst.LiftedMaterials" );
	}

	Texture noise;
	void Tick()
	{
		if ( !Application.IsHeadless && GameMount.Mounted is GameMount { IsMounted: true } mounted ) mounted.WarmUp();
		LiftedMaterials.Tick( Scene ); if ( noise.IsValid() || Application.IsHeadless || FrostbiteShaders.Finished == 0 || GameMount.Mounted is not GameMount { Noise: { } volume } ) return;
		noise = volume; Scene.RenderAttributes.Set( "FbperlinNoiseVolume", volume );
	}
}
