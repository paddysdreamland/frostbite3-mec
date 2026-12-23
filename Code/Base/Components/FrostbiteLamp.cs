using System;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>A lamp with a lens flare, worn on a bone. It only says where it is; <see cref="FrostbiteFlares"/> draws it on the camera.</summary>
[Alias( "Catalyst.CatalystLamp", "Frostbite3.MirrorsEdgeCatalyst.CatalystLamp" )]
public sealed class FrostbiteLamp : Component
{
	/// <summary>A bone's name as the game hashes it (what a worn flare names its bone by).</summary>
	static uint Hash( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return h; }
	const float Metre = MeshSetModelLoader.MetresToUnits;
	internal LampFlare Flare; internal GameMount Host; SkinnedModelRenderer on; BoneCollection.Bone bone; Rotation rests;

	internal static FrostbiteLamp Put( GameMount host, LampFlare flare, SkinnedModelRenderer on, Skeleton skeleton )
	{
		int i = Array.FindIndex( skeleton.Bones, b => Hash( b ) == flare.Bone ); if ( i < 0 || on.Model?.Bones.GetBone( skeleton.Bones[i] ) is not { } bone ) return null;
		var go = new GameObject( on.GameObject.Parent, true, "lamp" ) { NetworkMode = NetworkMode.Never }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		var l = go.AddComponent<FrostbiteLamp>(); (l.Host, l.Flare, l.on, l.bone, l.rests) = (host, flare, on, bone, FrostbiteLevel.ToTransform( skeleton.Model[i] ).Rotation); l.Stand(); return l;
	}

	ModelRenderer thing;
	/// <summary>One that is on a thing, a gun.</summary>
	internal static FrostbiteLamp Put( GameMount host, LampFlare flare, ModelRenderer thing )
	{
		var go = new GameObject( thing.GameObject.Parent, true, "lamp" ) { NetworkMode = NetworkMode.Never }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		var l = go.AddComponent<FrostbiteLamp>(); (l.Host, l.Flare, l.thing) = (host, flare, thing); l.Stand(); return l;
	}

	/// <summary>One that stands somewhere by itself, or on a thing that moves: then it belongs to that.</summary>
	internal static FrostbiteLamp Put( GameMount host, LampFlare flare, GameObject on, Transform at )
	{
		var go = new GameObject( on, true, "lamp" ) { WorldTransform = at.WithScale( 1 ), NetworkMode = NetworkMode.Never }; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		var l = go.AddComponent<FrostbiteLamp>(); (l.Host, l.Flare) = (host, flare); return l;
	}

	public void Stand()
	{
		if ( thing.IsValid() ) { WorldTransform = new( thing.WorldTransform.PointToWorld( MeshSetModelLoader.ToSbox( Flare.Offset ) * Metre ), thing.WorldRotation ); return; }
		if ( !on.IsValid() || !on.TryGetBoneTransform( bone, out var at ) ) return; var facing = at.Rotation * rests.Inverse;
		WorldTransform = new( at.Position + facing * MeshSetModelLoader.ToSbox( Flare.Offset ) * Metre, facing );
	}
	protected override void OnPreRender()
	{
		Stand(); if ( Scene.Camera is { } camera && camera.IsValid() && !Application.IsHeadless && Flare is not null && camera.WorldPosition.Distance( WorldPosition ) < Flare.Most * Metre && camera.GetComponent<FrostbiteFlares>() is null ) camera.AddComponent<FrostbiteFlares>().Flags |= ComponentFlags.NotSaved | ComponentFlags.NotNetworked;
	}
}
