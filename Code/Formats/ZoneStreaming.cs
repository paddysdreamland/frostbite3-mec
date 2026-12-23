using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// ZoneStreamerVistaEntityData (memory: frosty-mec-zone-streaming): low-detail stand-ins for the zones of
/// the streamer it names (ControlEntity = that ZoneStreamerEntityData's instance guid; in SP_MainCity, the
/// buildings grid). Entry i belongs to zone i: its Objects, and the Neighbours ring of zones it is meant
/// to be seen from.
/// </summary>
public class VistaSet
{
	public string Asset;
	public Guid ControlEntity;
	public readonly List<(int[] Ring, List<(string Blueprint, Matrix4x4 Transform)> Objects)> Zones = new();

	public static List<VistaSet> FindAll( FrostbiteFileSystem fs )
	{
		var result = new List<VistaSet>();
		foreach ( var name in fs.Ebx.Keys )
		{
			if ( !name.StartsWith( "overridenassets/", StringComparison.OrdinalIgnoreCase ) ) continue;
			var p = fs.ReadEbx( name );
			foreach ( var o in p?.Objects ?? new List<EbxObject>() )
			{
				if ( o.Type != "ZoneStreamerVistaEntityData" ) continue;
				var set = new VistaSet { Asset = name, ControlEntity = o.Get<Guid>( "ControlEntity" ) };
				foreach ( EbxObject zi in o.List( "ZoneInfos" ) )
				{
					var objects = new List<(string, Matrix4x4)>();
					foreach ( EbxObject mi in zi.List( "Objects" ) )
						if ( mi["Object"] is EbxPointer { Kind: EbxPointerKind.External } bp && fs.EbxByGuid.TryGetValue( bp.FileGuid, out var bpn ) )
							objects.Add( (bpn, Transforms.LinearTransform( mi.Get<EbxObject>( "Transform" ) )) );
					set.Zones.Add( (zi.List( "Neighbours" ).Select( n => Convert.ToInt32( n ) ).ToArray(), objects) );
				}
				result.Add( set );
			}
		}
		return result;
	}
}

/// <summary>One streaming zone: the bundle it loads, its neighbours and its trigger polygon.</summary>
public class StreamingZone
{
	public int Index;
	public string Bundle;            // SubWorldData name, null when HasBundle is false
	public int[] Neighbours = Array.Empty<int>();
	public float MinY, MaxY;         // height band (may be inverted in the data)
	/// <summary>Boundary edges (start, start + delta) in XZ, Frostbite space. Slots are edges, not an ordered loop.</summary>
	public (Vector2 A, Vector2 B)[] Edges = Array.Empty<(Vector2, Vector2)>();
	public Vector2 AabbMin, AabbMax;
}

/// <summary>
/// A ZoneStreamerEntityData (memory: frosty-mec-zone-streaming). The game loads the zone the camera
/// is in plus its Neighbours, and nothing else. Zone i's bundle is SubLevelPath + BundleNames[i];
/// BundleNames past the zone count are region bundles (parents in BundleParents).
/// </summary>
public class ZoneStreamer
{
	public string Asset;
	public string SubLevelPath;
	public readonly List<StreamingZone> Zones = new();
	public readonly List<string> RegionBundles = new();
	public Matrix4x4 Transform = Matrix4x4.Identity;
	/// <summary>The ZoneStreamerEntityData instance guid; a vista set names its controlling streamer by it.</summary>
	public Guid InstanceGuid;

	/// <summary>Every zone streamer in the game (they live in overridenassets/*_subworlddata).</summary>
	public static List<ZoneStreamer> FindAll( FrostbiteFileSystem fs )
	{
		var result = new List<ZoneStreamer>();
		foreach ( var name in fs.Ebx.Keys )
		{
			if ( !name.StartsWith( "overridenassets/", StringComparison.OrdinalIgnoreCase ) ) continue;
			var p = fs.ReadEbx( name );
			foreach ( var o in p?.Objects ?? new List<EbxObject>() )
				if ( o.Type == "ZoneStreamerEntityData" )
					result.Add( Read( fs, name, o ) );
		}
		return result;
	}

	static ZoneStreamer Read( FrostbiteFileSystem fs, string asset, EbxObject streamer )
	{
		var info = streamer.Get<EbxObject>( "Info" );
		var z = new ZoneStreamer { Asset = asset, SubLevelPath = info.Get<string>( "SubLevelPath" ), InstanceGuid = streamer.InstanceGuid };
		z.Transform = Transforms.LinearTransform( info.Get<EbxObject>( "Transform" ) );
		var names = info.List( "BundleNames" ).Select( x => x as string ).ToList();
		var zoneInfos = info.List( "ZoneInfos" );

		for ( int i = 0; i < zoneInfos.Count; i++ )
		{
			var zi = (EbxObject)zoneInfos[i];
			z.Zones.Add( new StreamingZone
			{
				Index = i,
				Bundle = zi.Get<bool>( "HasBundle" ) && i < names.Count ? (z.SubLevelPath + names[i]).ToLowerInvariant() : null,
				// a zone can list itself; drop that
				Neighbours = zi.List( "Neighbours" ).Select( n => Convert.ToInt32( n ) ).Where( n => n != i ).Distinct().ToArray(),
			} );
		}
		for ( int i = zoneInfos.Count; i < names.Count; i++ )
			z.RegionBundles.Add( (z.SubLevelPath + names[i]).ToLowerInvariant() );

		if ( info["GridResource"] is EbxResourceRef rr && fs.ResByRid.TryGetValue( rr.ResRid, out var res ) )
			ReadGrid( fs.Read( res ), z.Zones );
		return z;
	}

	/// <summary>
	/// Grid res, data form: u32 zoneCount, u32 vertCount; zoneCount x (lowest Y, THICKNESS, u32 blocks) - the second is how tall the zone
	/// is, not its top: read so, zones that share a footprint stack (45 of 88 such pairs touch within 2 m; read as a top, 1 did; 2026-12-22);
	/// vertex blocks SoA-4 (x[4] z[4] dx[4] dz[4] w[4]); zoneCount x AABB (minX, minZ, maxX, maxZ).
	/// Unused SIMD slots hold FLT_MAX.
	/// </summary>
	static void ReadGrid( byte[] d, List<StreamingZone> zones )
	{
		int zoneCount = BitConverter.ToInt32( d, 0 );
		int vertCount = BitConverter.ToInt32( d, 4 );
		if ( zoneCount != zones.Count ) return; // not this streamer's grid
		int p = 8;
		var blocks = new int[zoneCount];
		for ( int i = 0; i < zoneCount; i++ )
		{
			zones[i].MinY = BitConverter.ToSingle( d, p );
			zones[i].MaxY = zones[i].MinY + BitConverter.ToSingle( d, p + 4 );
			blocks[i] = BitConverter.ToInt32( d, p + 8 );
			p += 12;
		}
		for ( int i = 0; i < zoneCount; i++ )
		{
			var edges = new List<(Vector2, Vector2)>();
			for ( int b = 0; b < blocks[i]; b++, p += 80 )
				for ( int k = 0; k < 4; k++ )
				{
					float x = BitConverter.ToSingle( d, p + k * 4 );
					float zz = BitConverter.ToSingle( d, p + 16 + k * 4 );
					if ( x >= float.MaxValue || zz >= float.MaxValue ) continue;
					float dx = BitConverter.ToSingle( d, p + 32 + k * 4 );
					float dz = BitConverter.ToSingle( d, p + 48 + k * 4 );
					edges.Add( (new Vector2( x, zz ), new Vector2( x + dx, zz + dz )) );
				}
			zones[i].Edges = edges.ToArray();
		}
		int aabb = 8 + zoneCount * 12 + vertCount * 20;
		for ( int i = 0; i < zoneCount; i++, aabb += 16 )
		{
			zones[i].AabbMin = new Vector2( BitConverter.ToSingle( d, aabb ), BitConverter.ToSingle( d, aabb + 4 ) );
			zones[i].AabbMax = new Vector2( BitConverter.ToSingle( d, aabb + 8 ), BitConverter.ToSingle( d, aabb + 12 ) );
		}
	}

	/// <summary>
	/// The zone the camera is in. Footprint first; among matches prefer a band containing the
	/// camera height, then the tightest band. Height never rejects outright (memory: bands can be
	/// inverted, and a camera above every roof still belongs to the zone below it).
	/// </summary>
	public StreamingZone Locate( Vector3 frostbitePosition )
	{
		StreamingZone best = null;
		bool bestInBand = false;
		float bestBand = float.MaxValue;
		var xz = new Vector2( frostbitePosition.X, frostbitePosition.Z );
		foreach ( var zone in Zones )
		{
			if ( xz.X < zone.AabbMin.X || xz.X > zone.AabbMax.X || xz.Y < zone.AabbMin.Y || xz.Y > zone.AabbMax.Y ) continue;
			if ( !Contains( zone.Edges, xz ) ) continue;
			float lo = MathF.Min( zone.MinY, zone.MaxY ), hi = MathF.Max( zone.MinY, zone.MaxY );
			bool inBand = frostbitePosition.Y >= lo && frostbitePosition.Y <= hi;
			float band = hi - lo;
			if ( best is null || (inBand && !bestInBand) || (inBand == bestInBand && band < bestBand) )
			{
				best = zone; bestInBand = inBand; bestBand = band;
			}
		}
		return best;
	}

	/// <summary>Even-odd ray test over an unordered set of boundary edges.</summary>
	public static bool Contains( (Vector2 A, Vector2 B)[] edges, Vector2 p )
	{
		bool inside = false;
		foreach ( var (a, b) in edges )
		{
			if ( (a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X )
				inside = !inside;
		}
		return inside;
	}
}
