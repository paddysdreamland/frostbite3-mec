using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// A sound as its patch plays it, for the patches that come down to one player and one output: the ambience beds, most spots and
/// the distant one-shots. Patches that follow a speed or mix several players are not this simple, and are null.
/// </summary>
public sealed class AmbientSound
{
	public string Name, Wave;
	public bool Looping;
	/// <summary>Pieces that are one recording cut up: played one after the other from a random place, the end faded into the start.</summary>
	public bool Divisible;
	public float CrossFade = 0.5f, Amplitude = 1, HighPass;
	/// <summary>
	/// How loud it is marked, in decibels. The beds of a place have 65 to 75, the three for any small room, large room or hall only 60:
	/// those are meant to lie far behind. 76 are Faith's footsteps.
	/// </summary>
	public float Loudness = 60;
	// Downtown's bed by day is marked 1 decibel, like two other sounds. Until 2026-12-22 it was played like its neighbours here; the game's
	// code takes a configuration's Loudness whenever it is above 0, and a bed of 1 dB lies far under the HDR window's bottom: silent.
	/// <summary>Its output: Gain (dB), EnableHdr (placed in the HDR window, <see cref="HdrWindow"/>), BypassHeadroom, and MinDistance (where its fade begins, metres).</summary>
	public float Gain, MinDistance; public bool Hdr, Bypass;
	/// <summary>Around the listener, its channels 90 degrees apart and fixed to the world. Otherwise it stands somewhere.</summary>
	public bool Flat;
	/// <summary>
	/// Walls in between take its highs away (HFDampingObstruction, HFDampingOcclusion). Not the street through the lair's window: it
	/// stands just outside the blinds, whose collision is solid here, and would be gone in the very room it is named for. That
	/// exception is ours; how the game's own rays take the blinds is not known.
	/// </summary>
	public bool Muffled;
	/// <summary>One of the mixer's outdoor groups, which a roof overhead turns down (<c>RoomSense</c> in MirrorsEdgeCatalyst.Data).</summary>
	public bool Outdoor;
	/// <summary>Metres, decibels, and the slope there: how a sound that stands somewhere fades. Empty: not at all.</summary>
	public Vector3[] Curve = [];

	/// <summary>Decibels at a distance: the curve's points joined by a cubic that has their slopes, read from <see cref="MinDistance"/> on.</summary>
	public float Fade( float metres )
	{
		if ( Curve.Length == 0 ) return 0; metres = MathF.Max( 0, metres - MinDistance );
		if ( metres <= Curve[0].X ) return Curve[0].Y;
		for ( int i = 1; i < Curve.Length; i++ )
		{
			if ( metres > Curve[i].X ) continue;
			var (a, b) = (Curve[i - 1], Curve[i]); float w = b.X - a.X, t = (metres - a.X) / w, t2 = t * t, t3 = t2 * t;
			return (2 * t3 - 3 * t2 + 1) * a.Y + (t3 - 2 * t2 + t) * w * a.Z + (3 * t2 - 2 * t3) * b.Y + (t3 - t2) * w * b.Z;
		}
		return -100;
	}

	// a group and the groups it is in, up to one the room mixer turns down
	internal static bool Outdoors( FrostbiteFileSystem fs, object group )
	{
		if ( group is not EbxPointer { Kind: EbxPointerKind.External } g || fs.ReadEbx( g.FileGuid ) is not { } system ) return false;
		var at = system.Objects.FirstOrDefault( o => o?.InstanceGuid == g.InstanceGuid );
		for ( int depth = 0; at is not null && depth < 8; depth++ )
		{
			if ( at["Name"]?.ToString() is "AmbOutdoor" or "BigWorldOutdoor" or "AirOutdoor" or "LandOutdoor" or "OutdoorSpeakers" ) return true;
			int parent = Convert.ToInt32( at["ParentGroupIndex"] ?? -1 ); at = system.Objects.FirstOrDefault( o => o?.Type == "MixGroup" && Convert.ToInt32( o["GroupIndex"] ) == parent );
		}
		return false;
	}

	const uint WaveName = 2089277184, AmplitudeName = 698564572, HighPassName = 3806193119;   // hashes of the patches' own parameters; the last name is not known

	public static AmbientSound Read( FrostbiteFileSystem fs, string sound )
	{
		var p = sound is null ? null : fs.ReadEbx( sound ); if ( p?.Root is not { } root ) return null;
		string N( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } x && fs.EbxByGuid.TryGetValue( x.FileGuid, out var n ) ? n : null;
		var result = new AmbientSound { Name = sound[(sound.LastIndexOf( '/' ) + 1)..] };

		// a configuration names a patch and fills in its parameters
		var given = new Dictionary<uint, object>(); var patch = p;
		if ( root.Type == "SoundPatchConfigurationAsset" )
		{
			foreach ( var c in root.List( "ParameterConfigs" ).Select( p.Resolve ).Where( c => c is not null ) ) given[Convert.ToUInt32( c["NameHash"] )] = c["Asset"] ?? c["Value"];
			patch = N( root["Sound"] ) is { } name ? fs.ReadEbx( name ) : null;
		}
		if ( patch?.Root is not { Type: "SoundPatchAsset" } asset ) return null;
		// a configuration's own goes first; 0 is the patch's
		result.Loudness = root != asset && root.Get<float>( "Loudness" ) is > 0 and var marked ? marked : asset.Get<float>( "Loudness", 60 );

		var nodes = patch.Objects.Where( o => o?.Type?.EndsWith( "NodeData" ) == true ).ToList();
		if ( nodes.Any( n => n.Type is "PhysicsNodeData" or "MultiCrossfaderNodeData" ) ) return null;
		var players = nodes.Where( n => n.Type is "DivisibleLoopPlayerNodeData" or "SamplerNodeData" ).ToList(); var outputs = nodes.Where( n => n.Type is "FlatOutputNodeData" or "ConeOutputNodeData" ).ToList();
		if ( players.Count != 1 || outputs.Count != 1 ) return null;
		var (player, output) = (players[0], outputs[0]);
		result.Divisible = player.Type == "DivisibleLoopPlayerNodeData"; result.Looping = result.Divisible || player.Get<bool>( "Looping" );
		result.CrossFade = player.Get<float>( "CrossFadeLength", 0.5f );
		if ( player["Amplitude"] is EbxObject level && !level.Get<bool>( "IsConnected" ) ) result.Amplitude = Convert.ToSingle( level["UnconnectedValue"] );
		result.Wave = N( player["Wave"] ) ?? (given.TryGetValue( WaveName, out var w ) ? N( w ) : null) ?? nodes.Where( n => n.Type == "WaveSwitcherNodeData" ).SelectMany( n => n.List( "Waves" ) ).Select( N ).FirstOrDefault( n => n is not null );
		if ( result.Wave is null ) return null;

		float Default( uint name ) => patch.Objects.FirstOrDefault( o => o?.Type == "AudioGraphParameter" && Convert.ToUInt32( o["NameHash"] ) == name ) is { } o ? Convert.ToSingle( o["DefaultValue"] ) : float.NaN;
		float Value( uint name ) => given.TryGetValue( name, out var v ) && v is not EbxPointer && v is not null ? Convert.ToSingle( v ) : Default( name );
		if ( Value( AmplitudeName ) is var loud && float.IsFinite( loud ) ) result.Amplitude = loud;
		// the filter's corner is the node's own number, or comes in through the patch's parameter
		if ( nodes.FirstOrDefault( n => n.Type == "HighPassIir2NodeData" )?["Frequency"] is EbxObject corner )
			result.HighPass = !corner.Get<bool>( "IsConnected" ) ? Convert.ToSingle( corner["UnconnectedValue"] ) : Value( HighPassName ) is var cut && float.IsFinite( cut ) ? cut : 0;

		result.Outdoor = Outdoors( fs, output["MixGroup"] );
		result.Flat = output.Type == "FlatOutputNodeData"; result.Muffled = output.Get<float>( "HFDampingObstruction" ) > 0 || output.Get<float>( "HFDampingOcclusion" ) > 0;
		if ( result.Name.Equals( "lairstreetthroughwindow", StringComparison.OrdinalIgnoreCase ) ) result.Muffled = false;
		if ( output["AttenuationCurve"] is EbxObject curve ) result.Curve = curve.List( "Points" ).OfType<EbxObject>().Select( o => new Vector3( o.Get<float>( "X" ), o.Get<float>( "Y" ), o.Get<float>( "K" ) ) ).OrderBy( o => o.X ).ToArray();
		(result.Gain, result.Hdr, result.MinDistance) = (output.Get<float>( "Gain" ), output.Get<bool>( "EnableHdr" ), output.Get<float>( "MinDistance" ));
		result.Bypass = output["BypassHeadroom"] is EbxObject bypass && !bypass.Get<bool>( "IsConnected" ) && Convert.ToSingle( bypass["UnconnectedValue"] ) >= 0.5f;
		// a configuration's own settings for the output go first: its gain, its place in the HDR window, where its fade begins, and its curve if it has one
		if ( root != asset )
			foreach ( var c in root.List( "NodeConfigs" ).Select( p.Resolve ).Where( c => c?.Type?.EndsWith( "OutputNodeConfigData" ) == true ) )
				if ( c["Node"] is EbxPointer { Kind: EbxPointerKind.External } node && node.InstanceGuid == output.InstanceGuid )
				{
					(result.Gain, result.Hdr, result.MinDistance) = (c.Get<float>( "Gain" ), c.Get<bool>( "EnableHdr" ), c.Get<float>( "MinDistance" ));
					if ( c["AttenuationCurve"] is EbxObject own && own.List( "Points" ).OfType<EbxObject>().Select( o => new Vector3( o.Get<float>( "X" ), o.Get<float>( "Y" ), o.Get<float>( "K" ) ) ).OrderBy( o => o.X ).ToArray() is { Length: > 0 } points ) result.Curve = points;
				}
		return result;
	}
}

