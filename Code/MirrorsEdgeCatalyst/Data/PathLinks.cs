using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// One of the places where the game's enemies leave the navigation mesh on purpose (PathLinkEntityData with its PamPathLinkData): a vault over
/// something low, or a ledge they jump down from or climb up. Points as the game has them, in its world space and metres: two are the ends of the
/// way over, four are two edges, the first two on the side the link starts from. The connect line runs along the obstacle's near edge; Depth is
/// how deep the obstacle is. Normal links (doors) are not kept: those are walked.
/// </summary>
public sealed class PathLink
{
	public enum Kinds { Normal, JumpAcross, Vault, JumpDownOrClimbUp, Ladder }
	public Kinds Kind;
	/// <summary>Which way it may be taken: from the start side (Forward), towards it (Backward), or both.</summary>
	public bool Forward, Backward;
	/// <summary>Whether it is there from the start (ActiveAtStart); a few are switched on by their level's logic.</summary>
	public bool Active;
	public Vector3[] Points;
	public Vector3 LineStart, LineEnd;
	public float ForwardHeight, BackwardHeight, Depth;
	public string Layer;

	/// <summary>
	/// Every vault and every jump-down or climb-up link of a level: each layer of each of its worlds, missions' and the police chases' too (the
	/// geometry they are on is the city's; whether it is there is checked where they are used).
	/// </summary>
	public static List<PathLink> Read( FrostbiteFileSystem fs, string level )
	{
		var result = new List<PathLink>(); var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (world, worldTransform) in Levels.SubWorlds( fs, level ) )
		{
			EbxPartition p; try { p = fs.ReadEbx( world ); } catch { continue; }
			if ( p is null ) continue;
			foreach ( var o in p.Objects )
			{
				if ( o?.Type != "WorldPartReferenceObjectData" || o.Get<bool>( "Excluded" ) ) continue;
				if ( o["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } bp || !fs.EbxByGuid.TryGetValue( bp.FileGuid, out var layer ) ) continue;
				var t = Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * worldTransform;
				if ( !seen.Add( layer + "|" + t.Translation ) ) continue;
				EbxPartition lp; try { lp = fs.ReadEbx( layer ); } catch { continue; }
				if ( lp is null ) continue;
				foreach ( var e in lp.Objects )
					if ( e?.Type == "PathLinkEntityData" && Of( lp, e, t, layer ) is { } link ) result.Add( link );
			}
		}
		return result;
	}

	static PathLink Of( EbxPartition p, EbxObject e, Matrix4x4 layer, string name )
	{
		EbxObject Own( EbxObject o, string field ) => o?[field] is EbxPointer ptr ? p.Resolve( ptr ) : o?.Get<EbxObject>( field );
		var data = Own( Own( e, "LinkDat" ), "LinkData" );
		if ( data is null ) return null;
		var kind = (data["LinkType"] as EbxEnum?)?.Name switch { "PLT_Vault" => Kinds.Vault, "PLT_JumpDownOrClimbUp" => Kinds.JumpDownOrClimbUp, "PLT_JumpAcross" => Kinds.JumpAcross, "PLT_Ladder" => Kinds.Ladder, _ => Kinds.Normal };
		if ( kind is not (Kinds.Vault or Kinds.JumpDownOrClimbUp) ) return null;
		var own = Transforms.LinearTransform( e.Get<EbxObject>( "Transform" ) ) * layer;
		var points = e.List( "Points" ).OfType<EbxObject>().Select( v => Vector3.Transform( V( v ), own ) ).ToArray();
		if ( points.Length is not (2 or 4) ) return null;
		string direction = (e["Direction"] as EbxEnum?)?.Name ?? "PathLinkDirection_Both";
		var start = V( data.Get<EbxObject>( "ConnectLineStart" ) ); var end = V( data.Get<EbxObject>( "ConnectLineEnd" ) );
		float forward = data.Get<float>( "ForwardSideHeight" ), backward = data.Get<float>( "BackwardSideHeight" );
		return new PathLink
		{
			Kind = kind, Points = points, Layer = name, Active = e.Get<bool>( "ActiveAtStart", true ),
			Forward = direction != "PathLinkDirection_Backward", Backward = direction != "PathLinkDirection_Forward",
			LineStart = Vector3.Transform( start, layer ), LineEnd = Vector3.Transform( end, layer ), Depth = data.Get<float>( "Depth" ),
			ForwardHeight = Vector3.Transform( start with { Y = forward }, layer ).Y, BackwardHeight = Vector3.Transform( start with { Y = backward }, layer ).Y,
		};
	}

	static Vector3 V( EbxObject v ) => v is null ? Vector3.Zero : new Vector3( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) );
}
