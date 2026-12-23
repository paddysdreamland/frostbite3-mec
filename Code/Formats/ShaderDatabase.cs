using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// Catalyst's shader database (IShaderDatabase res, version 221): for every surface shader, per render path, the
/// solutions (one per permutation the engine may use) with their vertex and pixel bytecode, blend mode, render
/// mode and constants (texture slots, external values with defaults, sampler states).
///
/// Layout follows Frosty's ShaderViewerPlugin (ShaderData/ShaderDb.cs and friends) on its Mirror's Edge Catalyst
/// path only: the version-221 layout with the Catalyst profile's differences (no solution state hash but an
/// index, no solution pad, 24 bytes of solution data, sampler states with two extra uints, texture constants
/// with a 144-byte name, 8 vertex streams in a geometry declaration, 36 unknown bytes per shader map entry).
/// Shader keys are the lower-case djb2 hash of the shader's asset name (FrostyHash's "fnv": 5381, x33 ^ byte).
/// </summary>
public sealed class ShaderDatabase
{
	public const uint Version = 221;

	public sealed class Permutation
	{
		public int Offset, Size;            // DXBC bytes within the database res
		public int ConstantBlock, TextureBlock, BufferBlock;
		/// <summary>
		/// Vertex permutations: the D3D input elements the game builds this shader's input layout from, 24 bytes each - semantic index
		/// (TEXCOORDn), DXGI format, stream, byte offset, then two words (classification and step rate, both 0 on every hair permutation
		/// read). The offset is into the solution's geometry declaration, so input n is not element n (read 2026-12-21).
		/// </summary>
		public byte[] VertexRecords;
	}

	public sealed class TextureConstant { public byte Index, Type; public string Name; }
	public sealed class ExternalValue { public string Name; public ushort Index, ArraySize; public byte Size, Required, Type; public float[] Default; }
	public sealed class ExternalTexture { public string Name; public ushort Index; public byte Type, Flags; }
	public sealed class ExternalBuffer { public string Name; public ushort Index; public byte ValueType; public bool Required; }
	public sealed class Sampler
	{
		public uint Index;
		public int Filter, AddressU, AddressV, AddressW, ComparisonFunc;
		public float MipLodBias, MinLod, MaxLod;
		public uint MaxAnisotropy;
		public float[] BorderColor;
	}

	public sealed class Constants
	{
		public List<float[]> Values = new();
		public List<TextureConstant> Textures = new();
		public List<ExternalValue> ExternalValues = new();
		public List<ExternalTexture> ExternalTextures = new();
		public List<ExternalBuffer> ExternalBuffers = new();
		public List<Sampler> Samplers = new();
	}

	public sealed class Solution
	{
		public byte RenderFlags, SurfaceType, BlendMode, DispatchBlendMode;
		public bool DoubleSided => (RenderFlags & 1) != 0;
		public Permutation Vertex, Pixel;      // null when the solution has none
		public Constants VertexConstants, PixelConstants;
		public uint SurfaceShaderHash, VertexFragmentHash, GeometryDeclarationHash;
		public uint SkinningMethod, RenderMode, InstancingMethod;
		/// <summary>Raw fields not yet understood, kept for research: the solution's 64-bit state, its 24 data bytes, the
		/// solution-state info bytes (8 + 8). The blend state must be in here: the "blend mode" byte is 0 in every Catalyst solution.</summary>
		public ulong State; public byte[] Data, StateInfo1, StateInfo2;
	}

	public sealed class RenderPath
	{
		public uint Path, Quality;
		public readonly Dictionary<uint, (uint ShaderType, List<Solution> Solutions)> Shaders = new();
		/// <summary>Per shader, the 36 bytes after its type in the shader map (meaning under study: blend/translucency suspected).</summary>
		public readonly Dictionary<uint, byte[]> ShaderHeaders = new();
		/// <summary>The vertex layouts the solutions were built for, by GeometryDeclarationHash: each element's usage, format, offset
		/// and stream, in declaration order. A vertex shader's input TEXCOORDn is element n of its solution's declaration.</summary>
		public readonly Dictionary<uint, GeometryElement[]> GeometryDeclarations = new();
	}

	public readonly record struct GeometryElement( byte Usage, byte Format, byte Offset, byte Stream );

	public readonly List<RenderPath> RenderPaths = new();
	public byte[] Data { get; private set; }

	/// <summary>The bytecode of a permutation (a DXBC container).</summary>
	public ReadOnlySpan<byte> Bytecode( Permutation p ) => Data.AsSpan( p.Offset, p.Size );

	public static uint HashName( string name )
	{
		uint h = 5381;
		foreach ( var c in name.ToLowerInvariant() ) h = (h * 33) ^ (byte)c;
		return h;
	}

	public static ShaderDatabase Read( byte[] data )
	{
		var db = new ShaderDatabase { Data = data };
		var r = new Reader( data );
		uint pathCount = r.U32();
		for ( int p = 0; p < pathCount; p++ )
			db.RenderPaths.Add( ReadPath( r ) );
		return db;
	}

	static RenderPath ReadPath( Reader r )
	{
		var path = new RenderPath { Path = r.U32() };
		r.U32();                                   // database size
		uint version = r.U32();
		if ( version != Version ) throw new NotSupportedException( $"shader database version {version}, expected {Version}" );
		r.U32();                                   // path
		path.Quality = r.U32();

		var constants = new List<Constants>();
		for ( uint i = 0, n = r.U32(); i < n; i++ ) constants.Add( ReadConstants( r ) );

		// function blocks: kept only as counts (they map constants to engine functions)
		for ( uint i = 0, n = r.U32(); i < n; i++ ) { int c = r.U16(); r.U16(); r.Skip( c * 8 ); }
		for ( uint i = 0, n = r.U32(); i < n; i++ ) r.Skip( (int)r.U32() * 4 );
		for ( uint i = 0, n = r.U32(); i < n; i++ ) r.Skip( (int)r.U32() * 3 );

		var vs = new List<Permutation>();
		for ( uint i = 0, n = r.U32(); i < n; i++ )
		{
			var v = ReadPermutation( r ); vs.Add( v );
			r.Skip( (int)r.U32() );                // a DXBC container holding only the input signature
			v.VertexRecords = r.Bytes( (int)r.U32() * 24 );
			r.Skip( (int)r.U32() * 4 );            // pairs of u16 (0,0), (1,1), ... per input on the hair: not needed
			r.Skip( 4 );
		}
		var ps = new List<Permutation>();
		for ( uint i = 0, n = r.U32(); i < n; i++ ) { ps.Add( ReadPermutation( r ) ); r.U32(); }
		for ( uint i = 0, n = r.U32(); i < n; i++ ) { r.Skip( 16 ); r.Skip( (int)r.U32() ); r.Skip( 4 ); }   // geometry
		for ( uint i = 0, n = r.U32(); i < n; i++ ) { ReadPermutation( r ); r.U32(); }                        // hull
		for ( uint i = 0, n = r.U32(); i < n; i++ ) { ReadPermutation( r ); r.U32(); }                        // domain

		var solutions = new List<(Solution S, ulong Vs, ulong Ps, ulong VsC, ulong PsC)>();
		for ( uint i = 0, n = r.U32(); i < n; i++ )
		{
			r.U32();                               // Catalyst: an index where other games have a state hash
			var s = new Solution { RenderFlags = r.U8(), SurfaceType = r.U8(), BlendMode = r.U8(), DispatchBlendMode = r.U8() };
			s.State = r.U64();
			ulong vsIndex = r.U64(), psIndex = r.U64();
			r.U64(); r.U64(); r.U64();             // geometry, hull, domain permutations
			ulong vsConst = r.U64(), psConst = r.U64();
			r.U64(); r.U64(); r.U64();             // hull, domain, geometry constants
			s.Data = r.Bytes( 24 ); r.Skip( 16 );    // data, generic solution guid
			solutions.Add( (s, vsIndex, psIndex, vsConst, psConst) );
		}

		uint stateCount = r.U32();
		for ( int i = 0; i < stateCount; i++ )
		{
			uint surface = r.U32(), vertexFragment = r.U32(); r.U32(); uint geomDecl = r.U32();
			var info1 = r.Bytes( 8 ); var info2 = r.Bytes( 8 );
			if ( i >= solutions.Count ) continue;
			var s = solutions[i].S;
			s.SurfaceShaderHash = surface; s.VertexFragmentHash = vertexFragment; s.GeometryDeclarationHash = geomDecl;
			s.StateInfo1 = info1; s.StateInfo2 = info2;
			s.SkinningMethod = (uint)(info1[1] >> 4); s.RenderMode = (uint)(info1[1] & 0x0F); s.InstancingMethod = (uint)(info1[2] & 0x0F);
		}

		// geometry declarations (8 streams on Catalyst): hash, 16 x 4-byte elements, 8 x 2-byte streams, counts
		for ( uint i = 0, n = r.U32(); i < n; i++ )
		{
			uint hash = r.U32(); var raw = r.Bytes( 64 ); r.Skip( 16 ); int count = r.Bytes( 4 )[0];
			var elements = new GeometryElement[Math.Min( count, 16 )];
			for ( int e = 0; e < elements.Length; e++ ) elements[e] = new( raw[e * 4], raw[e * 4 + 1], raw[e * 4 + 2], raw[e * 4 + 3] );
			path.GeometryDeclarations.TryAdd( hash, elements );
		}

		foreach ( var (s, vsIndex, psIndex, vsConst, psConst) in solutions )
		{
			if ( vsIndex != ulong.MaxValue && vsIndex < (ulong)vs.Count ) s.Vertex = vs[(int)vsIndex];
			if ( psIndex > 0 && psIndex < (ulong)ps.Count ) s.Pixel = ps[(int)psIndex];   // 0 = none, as Frosty reads it
			// constants only where the stage exists, as Frosty attaches them
			if ( s.Vertex is not null && vsConst < (ulong)constants.Count ) s.VertexConstants = constants[(int)vsConst];
			if ( s.Pixel is not null && psConst < (ulong)constants.Count ) s.PixelConstants = constants[(int)psConst];
		}

		for ( uint i = 0, n = r.U32(); i < n; i++ )
		{
			uint key = r.U32(), shaderType = r.U32();
			path.ShaderHeaders[key] = r.Bytes( 36 );
			r.Skip( r.I32() * 16 );                // streamable textures
			r.Skip( r.I32() * 20 );                // streamable external textures
			var list = new List<Solution>();
			for ( int j = 0, c = r.I32(); j < c; j++ )
			{
				uint index = r.U32();
				if ( index < solutions.Count ) list.Add( solutions[(int)index].S );
			}
			path.Shaders[key] = (shaderType, list);
		}
		return path;
	}

	static Permutation ReadPermutation( Reader r )
	{
		r.Skip( 16 );                              // guid
		var p = new Permutation { Size = (int)r.U32() };
		p.Offset = r.Position;
		r.Skip( p.Size );
		r.U32();
		p.ConstantBlock = (int)r.U32(); p.TextureBlock = (int)r.U32(); p.BufferBlock = (int)r.U32();
		return p;
	}

	static Constants ReadConstants( Reader r )
	{
		int start = r.Position;
		uint size = r.U32(); r.U32();
		ulong valuesAt = r.U64(), texturesAt = r.U64(), extValuesAt = r.U64(), extTexturesAt = r.U64(), extBuffersAt = r.U64(), samplersAt = r.U64();
		r.U16(); r.U16();                          // constant count, value constant start
		int values = r.U8(), textures = r.U8(), extValues = r.U8(), extTextures = r.U8(), extBuffers = r.U8(), samplers = r.U8();
		var c = new Constants();

		r.Position = start + (int)valuesAt;
		for ( int i = 0; i < values; i++ ) c.Values.Add( new[] { r.F32(), r.F32(), r.F32(), r.F32() } );
		r.Position = start + (int)texturesAt;
		for ( int i = 0; i < textures; i++ ) { var t = new TextureConstant { Index = r.U8(), Type = r.U8() }; r.Skip( 6 ); t.Name = r.Str( 144 ); c.Textures.Add( t ); }
		r.Position = start + (int)extValuesAt;
		for ( int i = 0; i < extValues; i++ )
		{
			var v = new ExternalValue { Name = r.Str( 32 ) };
			r.U32();                               // handle
			v.Index = r.U16(); v.ArraySize = r.U16(); v.Size = r.U8(); v.Required = r.U8(); v.Type = r.U8(); r.Skip( 1 );
			v.Default = new[] { r.F32(), r.F32(), r.F32(), r.F32() };
			c.ExternalValues.Add( v );
		}
		r.Position = start + (int)extTexturesAt;
		for ( int i = 0; i < extTextures; i++ ) { var t = new ExternalTexture { Name = r.Str( 32 ) }; r.U32(); t.Index = r.U16(); t.Type = r.U8(); t.Flags = r.U8(); c.ExternalTextures.Add( t ); }
		r.Position = start + (int)extBuffersAt;
		for ( int i = 0; i < extBuffers; i++ ) { var b = new ExternalBuffer { Name = r.Str( 32 ) }; r.U32(); b.Index = r.U16(); b.ValueType = r.U8(); b.Required = r.U8() != 0; c.ExternalBuffers.Add( b ); }
		r.Position = start + (int)samplersAt;
		for ( int i = 0; i < samplers; i++ )
		{
			var s = new Sampler { Index = r.U32() };
			r.U32();
			s.Filter = r.I32(); s.AddressU = r.I32(); s.AddressV = r.I32(); s.AddressW = r.I32();
			s.MipLodBias = r.F32(); s.MaxAnisotropy = r.U32(); s.ComparisonFunc = r.I32();
			s.BorderColor = new[] { r.F32(), r.F32(), r.F32(), r.F32() };
			s.MinLod = r.F32(); s.MaxLod = r.F32();
			r.U64(); r.U32();
			c.Samplers.Add( s );
		}
		r.Position = start + (int)size;
		return c;
	}

	sealed class Reader( byte[] d )
	{
		public int Position;
		public byte U8() => d[Position++];
		public ushort U16() { var v = BitConverter.ToUInt16( d, Position ); Position += 2; return v; }
		public uint U32() { var v = BitConverter.ToUInt32( d, Position ); Position += 4; return v; }
		public int I32() { var v = BitConverter.ToInt32( d, Position ); Position += 4; return v; }
		public ulong U64() { var v = BitConverter.ToUInt64( d, Position ); Position += 8; return v; }
		public float F32() { var v = BitConverter.ToSingle( d, Position ); Position += 4; return v; }
		public void Skip( int n ) { if ( n < 0 || Position + n > d.Length ) throw new InvalidDataException( $"shader database: skip {n} at {Position} past {d.Length}" ); Position += n; }
		public byte[] Bytes( int n ) { var b = d.AsSpan( Position, n ).ToArray(); Position += n; return b; }
		public string Str( int n )
		{
			var sb = new StringBuilder();
			for ( int i = 0; i < n; i++ ) { byte c = d[Position + i]; if ( c != 0 ) sb.Append( (char)c ); }
			Position += n;
			return sb.ToString();
		}
	}
}

/// <summary>
/// Every shader database of the install merged the way Frosty merges them: per shader, its solutions from each database
/// one after another, in the order the engine loads them (shallowest path first: gameconfigurations/pamplonaconfig,
/// then levels/sp/sp_maincity/sp_maincity, then its sub-level crowds - checked against Frosty's harvest, 2026-12-14).
/// A solution's index here is the "permutation" number Frosty's tools and the decompile manifest use.
/// </summary>
public sealed class ShaderLibrary
{
	public readonly Dictionary<uint, List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)>> Shaders = new();
	public readonly Dictionary<uint, uint> ShaderTypes = new();
	public readonly List<(string Name, ShaderDatabase Db)> Databases = new();

	public static ShaderLibrary Load( IEnumerable<(string Name, byte[] Data)> databases )
	{
		var lib = new ShaderLibrary();
		foreach ( var (name, data) in databases.OrderBy( d => d.Name.Count( c => c == '/' ) ).ThenBy( d => d.Name, StringComparer.OrdinalIgnoreCase ) )
		{
			var db = ShaderDatabase.Read( data );
			lib.Databases.Add( (name, db) );
			foreach ( var path in db.RenderPaths )
				foreach ( var (key, (type, sols)) in path.Shaders )
				{
					if ( !lib.Shaders.TryGetValue( key, out var list ) ) lib.Shaders[key] = list = new();
					foreach ( var s in sols ) list.Add( (db, s) );
					lib.ShaderTypes.TryAdd( key, type );
				}
		}
		return lib;
	}

	public bool TryGet( string shaderAsset, out List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> solutions ) =>
		Shaders.TryGetValue( ShaderDatabase.HashName( shaderAsset ), out solutions );
}
