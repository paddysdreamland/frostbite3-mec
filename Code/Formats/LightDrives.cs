using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

using System.Numerics;

/// <summary>
/// What changes a light or a ball of haze while the level runs, as its prefab wires it. The Downtown nightclub's: the music's
/// LightIntensity (its kick, times 50, fading out from 30 to 100 metres) is the spots' Dimmer, and through clampf( v, 0.2, 0.22 )
/// the haze's EmissionScale; a looping 30 s timeline colours spots and haze (blue, cyan, yellow, red and back); a time switch has
/// the haze on from 18:00 to 05:00. What a property was given last stays until it is given another; before the music first plays,
/// the light's own value holds. That the colours between two keys run in a straight line is ours.
/// </summary>
public sealed class LightDrive
{
	/// <summary>The sound whose output it takes, and which output; null: none.</summary>
	/// <summary>The sound whose beat drives it: the game's own kind (Catalyst's Announcer), which only the game plays; and its output.</summary>
	public object Beat; public uint Output;
	/// <summary>A clampf the output goes through first.</summary>
	public float? Low, High;
	public (float Time, Vector3 Colour)[] Colours = []; public float Length, Rate = 1;
	/// <summary>Seconds of the day it is on from and until; null: always.</summary>
	public (float On, float Off)? Hours;
	/// <summary>What the beat gave it last, and the light's own Dimmer or EmissionScale, which holds until it plays.</summary>
	public float Last = 1, Own = 1;
	/// <summary>How much brighter than as placed it is now.</summary>
	public float Factor( float? beat ) => Beat is null ? 1 : Beaten( beat ) / MathF.Max( Own, 0.0001f );

	static int Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	static readonly int Dimmer = Id( "Dimmer" ), EmissionScale = Id( "EmissionScale" ), Color = Id( "Color" ), Emission = Id( "Emission" ), Enabled = Id( "Enabled" ), In = Id( "In" ),
		SetTrue = Id( "SetTrue" ), TurnedOn = Id( "OnTurnedOn" ), ClampF = Id( "clampf" );

	/// <summary>Its colour at a moment of the running level, if a timeline colours it.</summary>
	public Vector3? ColourAt( double seconds )
	{
		if ( Colours.Length == 0 || Length <= 0 ) return null; float t = (float)(seconds * Rate % Length); if ( t < 0 ) t += Length;
		if ( t <= Colours[0].Time ) return Colours[0].Colour;
		for ( int i = 1; i < Colours.Length; i++ ) if ( t <= Colours[i].Time ) { var (a, b) = (Colours[i - 1], Colours[i]); float w = b.Time - a.Time; return Vector3.Lerp( a.Colour, b.Colour, w <= 0 ? 1 : (t - a.Time) / w ); }
		return Colours[^1].Colour;
	}

	/// <summary>Whether it is on at this time of day, seconds (below 0: not known, so on).</summary>
	public bool Running( float seconds ) => Hours is not { } h || seconds < 0 || (h.On <= h.Off ? seconds >= h.On && seconds < h.Off : seconds >= h.On || seconds < h.Off);

	/// <summary>The beat's value now, if the sound gives one; else what it gave last.</summary>
	public float Beaten( float? value )
	{
		if ( value is { } v ) Last = Low is { } low ? Math.Clamp( v, low, MathF.Max( low, High ?? v ) ) : v;
		return Last;
	}

	/// <summary>The drives of a prefab's lights and haze, by the object's index; <paramref name="beat"/> is the sound placed with it, if any, and <paramref name="pulse"/> the output its beat comes out of.</summary>
	public static Dictionary<int, LightDrive> Read( EbxPartition p, object beat, uint pulse )
	{
		if ( p?.Root is null ) return null;
		var values = p.Root.List( "PropertyConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Convert.ToInt32( c["SourceFieldId"] ?? 0 ), To: p.Resolve( c["Target"] ), In: Convert.ToInt32( c["TargetFieldId"] ?? 0 )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		if ( values.Count == 0 ) return null;
		var events = p.Root.List( "EventConnections" ).OfType<EbxObject>().Select( c => (From: p.Resolve( c["Source"] ), Out: Convert.ToInt32( (c["SourceEvent"] as EbxObject)?["Id"] ?? 0 ), To: p.Resolve( c["Target"] ), In: Convert.ToInt32( (c["TargetEvent"] as EbxObject)?["Id"] ?? 0 )) ).Where( c => c.From is not null && c.To is not null ).ToList();
		Dictionary<int, LightDrive> result = null;
		foreach ( var target in p.Objects.Where( o => o?.Type is not null && (o.Type.EndsWith( "LightEntityData" ) || o.Type == "SimpleVolumetricsEntityData") ) )
		{
			var d = new LightDrive(); bool any = false;
			foreach ( var v in values.Where( v => v.To == target ) )
			{
				if ( (v.In == Dimmer || v.In == EmissionScale) && beat is not null )
				{
					d.Last = d.Own = target.Get<float>( v.In == Dimmer ? "Dimmer" : "EmissionScale", 1 );
					if ( v.From.Type == "SoundEntityData" && unchecked( (uint)v.Out ) == pulse ) (d.Beat, d.Output, any) = (beat, pulse, true);
					else if ( v.From.Type == "MathEntityData" && values.FirstOrDefault( w => w.To == v.From && w.From.Type == "SoundEntityData" && unchecked( (uint)w.Out ) == pulse ).From is not null )
					{
						(d.Beat, d.Output, any) = (beat, pulse, true);
						// the one sum seen: clampf( v, low, high ), its bounds as constants
						var code = (v.From["Assembly"] as EbxObject)?.List( "Instructions" ).OfType<EbxObject>().ToList() ?? new();
						string Op( EbxObject i ) => i["Code"] is EbxEnum c ? c.Name : i["Code"]?.ToString();
						if ( code.Any( i => Op( i ) == "MathOpCode_Func" && Convert.ToInt32( i["Param1"] ) == ClampF ) )
						{
							var constants = code.Where( i => Op( i ) == "MathOpCode_ConstF" ).Select( i => BitConverter.Int32BitsToSingle( Convert.ToInt32( i["Param1"] ) ) ).ToList();
							if ( constants.Count >= 2 ) (d.Low, d.High) = (constants[0], constants[1]);
						}
					}
				}
				// a colour from a timeline's colour track, through a splitter and a builder
				if ( (v.In == Color || v.In == Emission) && v.From.Type == "Vec3BuilderEntityData" )
				{
					var split = values.FirstOrDefault( w => w.To == v.From && w.From.Type == "Vec4SplitterEntityData" ).From;
					var feed = split is null ? default : values.FirstOrDefault( w => w.To == split && w.In == In && w.From.Type == "TimelineEntityData" );
					var track = feed.From is null ? null : p.Objects.FirstOrDefault( o => o?.Type == "ColorTrackData" && Convert.ToInt32( o["SourcePinId"] ?? 0 ) == feed.Out );
					if ( track is not null )
					{
						d.Colours = track.List( "Keyframes" ).OfType<EbxObject>().Select( k => (k.Get<float>( "Time" ), k["RGBColor"] is EbxObject c ? new Vector3( Convert.ToSingle( c["x"] ), Convert.ToSingle( c["y"] ), Convert.ToSingle( c["z"] ) ) : Vector3.One) ).OrderBy( k => k.Item1 ).ToArray();
						(d.Length, d.Rate) = (feed.From.Get<float>( "EndTime" ), feed.From.Get<float>( "PlaybackRate", 1 )); any |= d.Colours.Length > 0 && d.Length > 0;
					}
				}
				// on only at some hours: a bool a time switch sets
				if ( v.In == Enabled && v.From.Type == "BoolEntityData" )
					foreach ( var e in events.Where( e => e.To == v.From && e.In == SetTrue && e.From.Type == "TimeOfDaySwitchEntityData" ) )
					{ float on = e.From.Get<float>( "On" ), off = e.From.Get<float>( "Off" ); d.Hours = e.Out == TurnedOn ? (on, off) : (off, on); any = true; }
			}
			if ( any ) (result ??= new())[target.Index] = d;
		}
		return result;
	}
}
