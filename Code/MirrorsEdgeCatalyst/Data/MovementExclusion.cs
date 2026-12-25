namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System;
using System.Collections.Concurrent;
using System.Numerics;
using Frostbite3.Formats;

/// <summary>A box of a layer that switches some of Faith's moves off (PamMovementExclusionEntityData). World space, metres, Y up.</summary>
public sealed class MovementExclusion
{
	public Matrix4x4 Transform; public Vector3 HalfExtents; public bool Vault, HeaveUp, Hang, Wallrun, Magrope;

	/// <summary>The volume; null for anything else or a disabled one.</summary>
	public static MovementExclusion Read( EbxObject o, Matrix4x4 parent )
	{
		if ( o.Type != "PamMovementExclusionEntityData" || !o.Get<bool>( "Enabled", true ) ) return null;
		return new()
		{
			Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent,
			HalfExtents = o["HalfExtents"] is EbxObject he ? new Vector3( he.Get<float>( "x" ), he.Get<float>( "y" ), he.Get<float>( "z" ) ) : Vector3.Zero,
			Vault = o.Get<bool>( "ExcludeVault" ), HeaveUp = o.Get<bool>( "ExcludeHeaveUp" ), Hang = o.Get<bool>( "ExcludeHang" ), Wallrun = o.Get<bool>( "ExcludeWallrun" ), Magrope = o.Get<bool>( "ExcludeMagrope" ),
		};
	}
}

/// <summary>A box of a layer on whose slopes Faith slides down uncontrolled (PamUncontrollableSlideEntityData). World space, metres, Y up.</summary>
public sealed class UncontrollableSlide
{
	public Matrix4x4 Transform; public Vector3 HalfExtents;

	/// <summary>The volume; null for anything else or a disabled one.</summary>
	public static UncontrollableSlide Read( EbxObject o, Matrix4x4 parent )
	{
		if ( o.Type != "PamUncontrollableSlideEntityData" || !o.Get<bool>( "Enabled", true ) ) return null;
		return new()
		{
			Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent,
			HalfExtents = o["HalfExtents"] is EbxObject he ? new Vector3( he.Get<float>( "x" ), he.Get<float>( "y" ), he.Get<float>( "z" ) ) : Vector3.Zero,
		};
	}
}

/// <summary>What Faith may not do on a placed model, from its blueprint's PamStaticModelEntityData (89 of the game's 769 forbid something).</summary>
public readonly record struct ModelTraversal( bool CantClimb, bool CantStand, bool CantVault, bool CantWallrun )
{
	public bool Any => CantClimb || CantStand || CantVault || CantWallrun;

	static readonly ConcurrentDictionary<string, ModelTraversal> known = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// By the blueprint's name; read once. A member of the world's static model group has the flags of the blueprint it is made from (the game
	/// asks the group for the part's own; its member data has no such field, so they can only be the member type's).
	/// </summary>
	public static ModelTraversal Of( FrostbiteFileSystem fs, string blueprint ) => blueprint is null ? default : known.GetOrAdd( blueprint, name =>
	{
		var p = fs.ReadEbx( name ); var o = p?.Root is null ? null : p.Resolve( p.Root["Object"] );
		return o?.Type != "PamStaticModelEntityData" ? default : new( o.Get<bool>( "CantClimb" ), o.Get<bool>( "CantStand" ), o.Get<bool>( "CantVault" ), o.Get<bool>( "CantWallrun" ) );
	} );

	/// <summary>What was read already, without reading: for the main thread.</summary>
	public static ModelTraversal Known( string blueprint ) => blueprint is not null && known.TryGetValue( blueprint, out var f ) ? f : default;
}
