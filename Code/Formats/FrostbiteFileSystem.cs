using System;
using System.Collections.Generic;
using System.IO;

namespace Frostbite3.Formats;

public enum AssetKind { Ebx, Res, Chunk }

/// <summary>Where one asset's bytes live. Catalyst keeps every bundle asset in CAS.</summary>
public class AssetEntry
{
	public AssetKind Kind;
	public string Name;          // ebx/res name, or chunk guid as text
	public Guid ChunkId;
	public Sha1 Sha1;
	public Sha1 BaseSha1, DeltaSha1; // set when casPatchType == 2
	public long Size, OriginalSize;
	public uint ResType;
	public ulong ResRid;
	public byte[] ResMeta;
	public byte[] InlineData;
	public uint LogicalOffset, LogicalSize, RangeStart, RangeEnd;
	public int FirstBundle = -1;
}

/// <summary>
/// The whole Frostbite content index for one install: layout.toc → install-chunk catalogs and
/// superbundles → bundles → EBX, RES and chunk entries. Patch/ shadows Data/ file by file.
/// </summary>
public class FrostbiteFileSystem
{
	public readonly IGameFiles Files;
	public readonly CasStore Cas;
	public readonly List<string> SuperBundles = new();
	public readonly List<string> Bundles = new();
	public readonly Dictionary<string, AssetEntry> Ebx = new( StringComparer.OrdinalIgnoreCase );
	public readonly Dictionary<string, AssetEntry> Res = new( StringComparer.OrdinalIgnoreCase );
	public readonly Dictionary<ulong, AssetEntry> ResByRid = new();
	public readonly Dictionary<Guid, AssetEntry> Chunks = new();
	public readonly List<string> Warnings = new();

	static readonly string[] Sources = { "Patch", "Data" };

	/// <summary>What the game does its own way (<see cref="GameProfile"/>).</summary>
	public GameProfile Profile { get; }

	public FrostbiteFileSystem( IGameFiles files, GameProfile profile )
	{
		Files = files; Profile = profile ?? GameProfile.None;
		Cas = new CasStore( files );
	}

	/// <summary>Patch first, then Data, like the game itself.</summary>
	public string Resolve( string relative )
	{
		foreach ( var src in Sources )
		{
			var p = $"{src}/{relative}";
			if ( Files.FileExists( p ) ) return p;
		}
		return null;
	}

	byte[] ReadAll( string path )
	{
		using var s = Files.OpenRead( path );
		var data = new byte[s.Length];
		s.ReadExactly( data );
		return data;
	}

	public void Load( Action<string> progress = null )
	{
		var baseLayout = (Dictionary<string, object>)DbObject.ReadSigned( ReadAll( "Data/layout.toc" ) );
		var patchLayout = Files.FileExists( "Patch/layout.toc" )
			? (Dictionary<string, object>)DbObject.ReadSigned( ReadAll( "Patch/layout.toc" ) )
			: null;

		foreach ( Dictionary<string, object> sb in baseLayout.List( "superBundles" ) )
			AddUnique( SuperBundles, sb.Get<string>( "name" ).ToLowerInvariant() );
		if ( patchLayout is not null )
			foreach ( Dictionary<string, object> sb in patchLayout.List( "superBundles" ) )
				AddUnique( SuperBundles, sb.Get<string>( "name" ).ToLowerInvariant() );

		// Catalogs: one per install chunk, from whichever layout is newest. Data first, so Patch wins.
		var layout = patchLayout ?? baseLayout;
		var manifest = layout.Get<Dictionary<string, object>>( "installManifest" );
		foreach ( Dictionary<string, object> chunk in manifest.List( "installChunks" ) )
		{
			if ( chunk.Get<bool>( "testDLC" ) ) continue;
			var name = chunk.Get<string>( "name" );
			Cas.LoadCatalog( $"Data/Win32/{name}/cas.cat" );
			Cas.LoadCatalog( $"Patch/Win32/{name}/cas.cat" );
		}
		progress?.Invoke( $"catalogs: {Cas.EntryCount} entries, {Cas.PatchCount} patch entries" );

		foreach ( var sbName in SuperBundles )
			LoadSuperBundle( sbName, progress );
	}

	static void AddUnique( List<string> list, string value )
	{
		if ( !list.Contains( value ) ) list.Add( value );
	}

	void LoadSuperBundle( string name, Action<string> progress )
	{
		// superbundle names look like "win32/downtown0"; the folder on disk is "Win32"
		var relative = "Win32" + name[(name.IndexOf( '/' ))..];
		var tocPath = Resolve( relative + ".toc" );
		if ( tocPath is null )
		{
			Warnings.Add( $"superbundle {name}: no toc" );
			return;
		}

		var toc = (Dictionary<string, object>)DbObject.ReadSigned( ReadAll( tocPath ) );
		var sbPath = tocPath[..^4] + ".sb";

		if ( !toc.Get<bool>( "cas" ) )
			Warnings.Add( $"superbundle {name}: toc is not cas-based ({tocPath})" );

		// Chunks listed directly in the toc
		foreach ( Dictionary<string, object> c in toc.List( "chunks" ) )
		{
			var id = c.Get<Guid>( "id" );
			Chunks[id] = new AssetEntry
			{
				Kind = AssetKind.Chunk,
				ChunkId = id,
				Name = id.ToString(),
				Sha1 = c.Get<Sha1>( "sha1" ),
			};
		}

		var bundles = toc.List( "bundles" );
		if ( bundles.Count == 0 ) return;

		using var sbStream = Files.OpenRead( sbPath );
		foreach ( Dictionary<string, object> b in bundles )
		{
			var bundleName = b.Get<string>( "id" );
			long offset = b.Get<long>( "offset" );
			long size = b.Get<long>( "size" );
			int bundleId = Bundles.Count;
			Bundles.Add( bundleName );

			var buffer = new byte[size];
			sbStream.Position = offset;
			sbStream.ReadExactly( buffer );

			Dictionary<string, object> bundle;
			try
			{
				int pos = 0;
				bundle = DbObject.Read( buffer, ref pos, out _ ) as Dictionary<string, object>;
			}
			catch ( Exception ex )
			{
				Warnings.Add( $"bundle {bundleName} in {sbPath} @ {offset}: {ex.Message}" );
				continue;
			}
			if ( bundle is null )
			{
				Warnings.Add( $"bundle {bundleName}: not a DbObject (delta={b.Get<bool>( "delta" )}, base={b.Get<bool>( "base" )})" );
				continue;
			}

			foreach ( Dictionary<string, object> e in bundle.List( "ebx" ) )
				Add( Ebx, ReadEntry( e, AssetKind.Ebx, bundleId ) );

			foreach ( Dictionary<string, object> e in bundle.List( "res" ) )
			{
				var entry = ReadEntry( e, AssetKind.Res, bundleId );
				entry.ResType = (uint)e.Get<long>( "resType" );
				entry.ResRid = (ulong)e.Get<long>( "resRid" );
				entry.ResMeta = e.Get<byte[]>( "resMeta" );
				if ( Add( Res, entry ) && entry.ResRid != 0 )
					ResByRid[entry.ResRid] = Res[entry.Name];
			}

			foreach ( Dictionary<string, object> e in bundle.List( "chunks" ) )
			{
				var entry = ReadEntry( e, AssetKind.Chunk, bundleId );
				entry.ChunkId = e.Get<Guid>( "id" );
				entry.Name = entry.ChunkId.ToString();
				entry.LogicalOffset = (uint)e.Get<long>( "logicalOffset" );
				entry.LogicalSize = (uint)e.Get<long>( "logicalSize" );
				entry.RangeStart = (uint)e.Get<long>( "rangeStart" );
				entry.RangeEnd = (uint)e.Get<long>( "rangeEnd" );
				if ( !Chunks.TryGetValue( entry.ChunkId, out var existing ) || existing.Sha1.IsZero )
					Chunks[entry.ChunkId] = entry;
			}
		}
	}

	static AssetEntry ReadEntry( Dictionary<string, object> e, AssetKind kind, int bundleId )
	{
		var entry = new AssetEntry
		{
			Kind = kind,
			Name = e.Get<string>( "name" ),
			Sha1 = e.Get<Sha1>( "sha1" ),
			Size = e.Get<long>( "size" ),
			OriginalSize = e.Get<long>( "originalSize" ),
			InlineData = e.Get<byte[]>( "idata" ),
			FirstBundle = bundleId,
		};
		if ( e.Get<int>( "casPatchType" ) == 2 )
		{
			entry.BaseSha1 = e.Get<Sha1>( "baseSha1" );
			entry.DeltaSha1 = e.Get<Sha1>( "deltaSha1" );
		}
		return entry;
	}

	/// <summary>
	/// The first bundle to list an asset keeps it unless a later listing carries a patch, matching
	/// Frosty. Returns true when the entry was added or replaced.
	/// </summary>
	static bool Add( Dictionary<string, AssetEntry> map, AssetEntry entry )
	{
		if ( map.TryGetValue( entry.Name, out var existing ) )
		{
			if ( entry.Sha1 == existing.Sha1 || entry.DeltaSha1.IsZero ) return false;
		}
		map[entry.Name] = entry;
		return true;
	}

	/// <summary>EBX partition guid → asset name. External pointers name partitions by guid only.</summary>
	public readonly Dictionary<Guid, string> EbxByGuid = new();

	/// <summary>EBX name → root instance type, from the same header read. Null type when the header spans past the first block.</summary>
	public readonly Dictionary<string, string> EbxRootType = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Fill <see cref="EbxByGuid"/>. The partition guid sits at byte 0x28 of every EBX, so only the
	/// first CAS block of each file is decoded.
	/// </summary>
	public void BuildGuidIndex()
	{
		foreach ( var e in Ebx.Values )
		{
			byte[] head;
			if ( e.InlineData is not null || !e.DeltaSha1.IsZero ) head = Read( e );
			else head = Cas.ReadFirstBlock( e.Sha1 );
			if ( head.Length < 0x38 || !EbxReader.IsEbx( head ) )
			{
				Warnings.Add( $"ebx {e.Name}: no header" );
				continue;
			}
			EbxByGuid[new Guid( head.AsSpan( 0x28, 16 ) )] = e.Name;
			try { EbxRootType[e.Name] = EbxReader.ReadHeader( head ).RootType; }
			catch ( Exception ) { EbxRootType[e.Name] = null; }
		}
	}

	public EbxPartition ReadEbx( string name ) => Ebx.TryGetValue( name, out var e ) ? EbxReader.Read( Read( e ) ) : null;

	public EbxPartition ReadEbx( Guid partition ) => EbxByGuid.TryGetValue( partition, out var name ) ? ReadEbx( name ) : null;

	/// <summary>
	/// TextureAsset name → DDS bytes for TextureLoader.FromDds, with the header and format it came from.
	/// Arrays, cubes and volumes return only their first slice (see TextureFormats.ToDds). No side is longer than <paramref name="longest"/>, 0 for any.
	/// </summary>
	public (byte[] Dds, TextureResource Header, DxgiFormat Format) ReadTextureDds( string textureAsset, int longest = 0 )
	{
		var ebx = ReadEbx( textureAsset ) ?? throw new FileNotFoundException( $"no texture asset {textureAsset}" );
		if ( ebx.Root["Resource"] is not EbxResourceRef rr || !ResByRid.TryGetValue( rr.ResRid, out var res ) )
			throw new FileNotFoundException( $"{textureAsset}: texture res not found" );
		var header = TextureResource.Read( Read( res ), res.ResMeta );
		var format = TextureFormats.FromRenderFormat( header.PixelFormat )
			?? throw new NotSupportedException( $"{textureAsset}: RenderFormat {header.PixelFormat}" );
		if ( !Chunks.TryGetValue( header.ChunkId, out var chunk ) )
			throw new FileNotFoundException( $"{textureAsset}: chunk {header.ChunkId} not found" );
		(header, var pixels) = TextureFormats.Smaller( header, Read( chunk ), format, longest ); return (TextureFormats.ToDds( header, pixels, format ), header, format);
	}

	/// <summary>A texture array asset as s&amp;box builder data (see TextureFormats.ToSboxArray).</summary>
	public (byte[] Data, TextureResource Header, DxgiFormat Format, int Slices, int Mips) ReadTextureArray( string textureAsset, int longest = 0 )
	{
		var ebx = ReadEbx( textureAsset ) ?? throw new FileNotFoundException( $"no texture asset {textureAsset}" );
		if ( ebx.Root["Resource"] is not EbxResourceRef rr || !ResByRid.TryGetValue( rr.ResRid, out var res ) )
			throw new FileNotFoundException( $"{textureAsset}: texture res not found" );
		var header = TextureResource.Read( Read( res ), res.ResMeta );
		var format = TextureFormats.FromRenderFormat( header.PixelFormat )
			?? throw new NotSupportedException( $"{textureAsset}: RenderFormat {header.PixelFormat}" );
		if ( !Chunks.TryGetValue( header.ChunkId, out var chunk ) )
			throw new FileNotFoundException( $"{textureAsset}: chunk {header.ChunkId} not found" );
		(header, var pixels) = TextureFormats.Smaller( header, Read( chunk ), format, longest ); var data = TextureFormats.ToSboxArray( header, pixels, format, out int slices, out int mips );
		return (data, header, format, slices, mips);
	}

	public byte[] Read( AssetEntry entry )
	{
		if ( entry.InlineData is not null ) return CasStore.DecodeBlocks( entry.InlineData );
		if ( !entry.DeltaSha1.IsZero ) return Cas.ReadPatched( entry.BaseSha1, entry.DeltaSha1 );
		return Cas.Read( entry.Sha1 );
	}
}
