using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A helmet, or whatever else somebody wears that can break. It goes with a bone, shows as much of itself as is left, and when that
/// changes it flies to pieces as the game has it. On each machine its own; how much is left is the wearer's to say.
/// </summary>
[Alias( "Catalyst.CatalystWorn" )]
public sealed class CatalystWorn : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	internal CatalystMount Host; internal Worn What; internal SkinnedModelRenderer On; BoneCollection.Bone bone; Rotation rests; ModelRenderer shown; int state = -1;

	/// <summary>How the game tells bones apart here.</summary>
	internal static uint Hash( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return h; }

	/// <summary>Null if the body has no such bone.</summary>
	internal static CatalystWorn Put( CatalystMount host, Worn what, SkinnedModelRenderer on, Skeleton skeleton )
	{
		int i = Array.FindIndex( skeleton.Bones, b => Hash( b ) == what.Bone ); if ( i < 0 || on.Model?.Bones.GetBone( skeleton.Bones[i] ) is not { } bone ) return null;
		var go = new GameObject( on.GameObject.Parent, true, "worn" ) { NetworkMode = NetworkMode.Never }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		var w = go.AddComponent<CatalystWorn>(); (w.Host, w.What, w.On, w.bone) = (host, what, on, bone); w.rests = CatalystLevel.ToTransform( skeleton.Model[i] ).Rotation; w.shown = go.AddComponent<ModelRenderer>(); w.Left( float.MaxValue, true ); w.Stand(); return w;
	}

	/// <summary>Whether there is anything left of it that a blow could land on.</summary>
	public bool Whole => state >= 0 && state < What.States.Count - 1;

	/// <summary>So much is left of it. What becomes of it at that is seen and heard, unless it was like that from the start.</summary>
	public void Left( float health, bool quietly = false )
	{
		int now = What.StateOf( health ); if ( now <= state ) return; int was = state; state = now; shown.Model = Host.LoadPart( What.Mesh, What.States[now].Part ); LiftedMaterials.Settle( Host, shown ); if ( quietly ) return;
		for ( int i = was + 1; i <= now; i++ )
		{
			foreach ( var sound in What.States[i].Sounds ) { var at = WorldPosition; Scene.GetSystem<FrostbiteOneShots>()?.Play( Host, sound, SoundGraph.Start, () => at ); }
			foreach ( var shards in What.States[i].Shards ) Scene.GetSystem<CatalystEffects>()?.Shatter( Host, shards, WorldTransform );
		}
	}
	/// <summary>All of it at once.</summary>
	public void Break() => Left( 0 );

	/// <summary>The game gives its place as seen from the one who wears it, not from the bone, which lies on its side.</summary>
	public void Stand()
	{
		if ( !On.IsValid() || !On.TryGetBoneTransform( bone, out var at ) ) return; var facing = at.Rotation * rests.Inverse;
		WorldTransform = new( at.Position + facing * MeshSetModelLoader.ToSbox( What.Offset ) * Metre, facing );
	}
	protected override void OnPreRender() => Stand();
}
