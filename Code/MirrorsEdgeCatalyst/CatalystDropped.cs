using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>A weapon somebody has let go of: it is heard when it meets the floor, as the game's material grid has it for what weapons are made of.</summary>
[Alias( "Catalyst.CatalystDropped" )]
public sealed class CatalystDropped : Component, Component.ICollisionListener
{
	internal CatalystMount Host; TimeSince heard = 100;
	/// <summary>The body of who had it. It lies there as long as that does.</summary>
	internal GameObject Of;
	protected override void OnUpdate() { if ( !Of.IsValid() ) DestroyGameObject(); }

	/// <summary>The one sound all of them have (material 37, against anything), and how hard it must land, which is ours.</summary>
	const string Impact = "me_sound/materials/collision/specialobjects/weapon_impact"; const float Softest = 40;
	/// <summary>The patch's own parameter for how fast it was, up to six metres a second, by the hash of its name.</summary>
	const uint Speed = 230887042;

	public void OnCollisionStart( Collision hit )
	{
		if ( Application.IsHeadless || Host?.Frostbite is null || heard < 0.15f || hit.Contact.Speed.Length < Softest ) return; heard = 0; var at = WorldPosition; var self = this;
		Scene.GetSystem<FrostbiteOneShots>()?.Play( Host, Impact, SoundGraph.Start, () => self.IsValid() ? self.WorldPosition : at, 0, 0, [(Speed, hit.Contact.Speed.Length / MeshSetModelLoader.MetresToUnits)] );
	}
}
