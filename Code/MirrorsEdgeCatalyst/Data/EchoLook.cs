using System;
using System.Collections.Generic;
using System.Linq;
using Vec4 = System.Numerics.Vector4;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>Four numbers that change over time, a curve for each.</summary>
public sealed class FbTrack
{
	public FbKeyCurve[] Curves = []; public float Lasts;
	public Vec4 At( float t ) { float V( int i ) => i < Curves.Length ? Curves[i].Evaluate( t ) : 1; return new( V( 0 ), V( 1 ), V( 2 ), V( 3 ) ); }

	/// <summary>The colours of a ColorTrackData, straight from one to the next, or the four curves of a Vec4TrackData.</summary>
	public static FbTrack Read( EbxPartition p, EbxObject track )
	{
		static float F( object v, float otherwise = 0 ) => v is null ? otherwise : Convert.ToSingle( v );
		if ( track.Type == "ColorTrackData" )
		{
			var keys = track.List( "Keyframes" ).OfType<EbxObject>().OrderBy( k => F( k["Time"] ) ).ToList(); var times = keys.Select( k => F( k["Time"] ) ).ToArray();
			return new() { Curves = new[] { "x", "y", "z", "w" }.Select( n => FbKeyCurve.Straight( times, keys.Select( k => F( k.Get<EbxObject>( "RGBColor" )?[n] ) ).ToArray() ) ).ToArray(), Lasts = times.LastOrDefault() };
		}
		return new() { Curves = new[] { "X", "Y", "Z", "W" }.Select( n => p.Resolve( p.Resolve( track[n] )?["CurveData"] ) is { } c ? FbKeyCurve.Read( c ) : FbKeyCurve.Straight( [0], [1] ) ).ToArray() };
	}
}

/// <summary>
/// The Echo is a projection of light: the game has wired into his blueprint what becomes of it. Every blow makes him flash and go
/// on to the next colour, so that one sees how much he has left, and with the last one he flickers out.
/// </summary>
public sealed class EchoLook
{
	/// <summary>What his light is multiplied with when he is struck, and when he goes out.</summary>
	public FbTrack Flash, Ends;
	/// <summary>His colour, and the numbers of his shader for how broken the picture is, from whole to the last.</summary>
	public FbTrack Colour, Damage;
	/// <summary>How fast those go on, and where they stop until the next blow.</summary>
	public float Speed = 1; public float[] Stops = [];
	/// <summary>How long the last flicker takes, the effect that goes with it, and when that comes.</summary>
	public float Lasts; public string Effect; public float EffectAt;

	/// <summary>What the shader calls the two.</summary>
	public const string ColourName = "ColorParam", DamageName = "DamageParam";

	public static EchoLook Read( FrostbiteFileSystem fs, EbxPartition p )
	{
		const int struck = -277589712, died = 2008897511;
		static int I( object v ) => v is null ? 0 : Convert.ToInt32( v ); static float F( object v, float otherwise ) => v is null ? otherwise : Convert.ToSingle( v );
		if ( !p.Objects.Any( o => o?.Type == "Vec4HubEntityData" ) ) return null;
		var events = p.Root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Event: I( (c["SourceEvent"] as EbxObject)?["Id"] ), To: p.Resolve( c["Target"] )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		var values = p.Root.List( "PropertyConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Field: I( c["SourceFieldId"] ), To: p.Resolve( c["Target"] )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		bool Starts( int what, EbxObject timeline ) => events.Any( e => e.From.Type == "PamAIHealthComponentData" && e.Event == what && (e.To == timeline || e.To.Type == "EventSplitterEntityData" && events.Any( n => n.From == e.To && n.To == timeline )) );
		var look = new EchoLook();
		foreach ( var line in p.Objects.Where( o => o?.Type == "TimelineEntityData" ) )
			foreach ( var track in p.Resolve( line["TimelineData"] )?.List( "Children" ).Select( p.Resolve ).Where( t => t is not null ) ?? [] )
			{
				int pin = I( track["SourcePinId"] );
				if ( track.Type == "EventTrackData" )
				{
					var times = track.List( "Keyframes" ).OfType<EbxObject>().Select( k => F( k["Time"], 0 ) ).ToArray();
					foreach ( var e in events.Where( e => e.From == line && e.Event == pin ) )
						if ( e.To == line ) look.Stops = times;
						else if ( e.To.Type == "EffectComponentData" && Starts( died, line ) && e.To["Effect"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var fx ) ) (look.Effect, look.EffectAt) = (fx, times.FirstOrDefault());
					continue;
				}
				if ( track.Type is not ("ColorTrackData" or "Vec4TrackData") || values.FirstOrDefault( v => v.From == line && v.Field == pin ).To is not { } to ) continue; var read = FbTrack.Read( p, track );
				if ( to.Type == "Vec4HubEntityData" ) { if ( Starts( died, line ) ) (look.Ends, look.Lasts) = (read, F( line["EndTime"], read.Lasts )); else if ( Starts( struck, line ) ) look.Flash = read; }
				else if ( to.Type == "MathEntityData" ) { look.Colour = read; look.Speed = F( line["PlaybackRate"], 1 ); }
				else if ( to.Type == "ShaderParameterEntityData" ) look.Damage = read;
			}
		return look.Colour is null ? null : look;
	}
}
