using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// A timeline that starts by itself and runs over and over (TimelineEntityData: AutoPlay, Looping): monorails, lifts, revolving
/// signs, antennas, fans, blimps. Some run backwards or at a fraction of their speed.
/// </summary>
public sealed class LoopTimeline
{
	public float Length, Rate = 1;
	/// <summary>Seconds into it after running for some time.</summary>
	public float At( double running ) { double t = running * Rate % Length; return (float)(t < 0 ? t + Length : t); }
}

/// <summary>One thing a timeline moves: curves for its place and its three angles (StaticModelLayeredTransformTrackData and its like).</summary>
public sealed class Motion
{
	/// <summary>A layer sets the place, or is added to what is below along the thing's own axes.</summary>
	sealed record Layer( bool Added, FbKeyCurve[] Curves );

	public LoopTimeline Timeline; public int Pin; readonly List<Layer> layers = new(); Matrix4x4 origin = Matrix4x4.Identity;

	static readonly string[] Fields = ["TranslationX", "TranslationY", "TranslationZ", "RotationX", "RotationY", "RotationZ"];

	public static Motion Read( EbxPartition p, EbxObject track, LoopTimeline timeline, Matrix4x4 origin )
	{
		var m = new Motion { Timeline = timeline, Pin = Convert.ToInt32( track["SourcePinId"] ?? 0 ), origin = origin };
		foreach ( var l in track.List( "LayerTracks" ).Select( p.Resolve ) )
			if ( l?.Type == "KeyedTransformLayerData" ) m.layers.Add( new( l["Blendtype"]?.ToString().EndsWith( "Additive" ) == true, Fields.Select( f => p.Resolve( p.Resolve( l[f] )?["CurveData"] ) is { } c ? FbKeyCurve.Read( c ) : new() ).ToArray() ) );
		return m.layers.Count > 0 ? m : null;
	}

	/// <summary>
	/// One that turns, or swings between two angles, for as long as it is there (SimpleRotationEntityData): fans, dishes, boats at
	/// anchor. About its own axis where it stands. How a swing goes between its ends the data does not say; a sine is our choice.
	/// </summary>
	sealed record Spin( Vector3 Axis, float Speed, float Min, float Max, float Frequency );
	readonly List<Spin> spins = new(); Matrix4x4 rest = Matrix4x4.Identity;
	/// <summary>Up to so many seconds one placement is ahead of another, so that a row of fans does not turn as one.</summary>
	public float Apart { get; private set; }
	public bool Turns => Timeline is null;

	public static Motion Turning( EbxPartition p, EbxObject rotation, EbxObject thing )
	{
		var m = new Motion { rest = Transforms.LinearTransform( thing.Get<EbxObject>( "BlueprintTransform" ) ) };
		foreach ( var t in rotation.List( "TransformModifiers" ).Select( p.Resolve ) )
		{
			if ( t?.Type is not ("RotationTransformModifierData" or "PingPongRotationTransformModifierData") ) continue;
			var axis = t["RotationAxis"]?.ToString() switch { "raX" => Vector3.UnitX, "raY" => Vector3.UnitY, "raZ" => Vector3.UnitZ, _ => t.Get<EbxObject>( "RotationAxisVec" ) is { } v ? new Vector3( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) ) : default };
			if ( axis.LengthSquared() < 1e-6f ) continue; m.Apart = MathF.Max( m.Apart, t.Get<float>( "RandomTimingToApply" ) );
			m.spins.Add( new( Vector3.Normalize( axis ), t.Get<float>( "DegreesPerSecond" ), t.Get<float>( "MinAngleInDegrees" ), t.Get<float>( "MaxAngleInDegrees" ), t.Get<float>( "Frequency" ) ) );
		}
		return m.spins.Count > 0 ? m : null;
	}

	/// <summary>Where it is, in its prefab, after running for some time.</summary>
	public Matrix4x4 After( double running )
	{
		if ( Timeline is not null ) return At( Timeline.At( running ) );
		var at = rest;
		for ( int i = spins.Count - 1; i >= 0; i-- )
		{
			var s = spins[i]; double degrees = s.Frequency > 0 ? s.Min + (s.Max - s.Min) * (0.5 + 0.5 * Math.Sin( running * s.Frequency % 1 * Math.Tau )) : running * s.Speed % 360;
			at = Matrix4x4.CreateFromAxisAngle( s.Axis, (float)(degrees * Math.PI / 180) ) * at;
		}
		return at;
	}

	/// <summary>Where it is at a moment of the timeline, in its prefab. The angles turn about X, then Y, then Z: so the monorails' cars point along their own path.</summary>
	public Matrix4x4 At( float t )
	{
		var at = Matrix4x4.Identity; const float rad = MathF.PI / 180;
		foreach ( var l in layers )
		{
			float C( int i ) => l.Curves[i].Evaluate( t ); float A( int i ) => l.Curves[i].Angle( t ) * rad;
			var own = Matrix4x4.CreateRotationX( A( 3 ) ) * Matrix4x4.CreateRotationY( A( 4 ) ) * Matrix4x4.CreateRotationZ( A( 5 ) ) * Matrix4x4.CreateTranslation( C( 0 ), C( 1 ), C( 2 ) );
			at = l.Added ? own * at : own;
		}
		return at * origin;
	}
}

/// <summary>A moving thing in the world, and what it rides on if that moves too.</summary>
public sealed class Carrier
{
	public Motion Motion;
	/// <summary>Where the level has it standing, and its prefab's place: in the world, or on what carries that.</summary>
	public Matrix4x4 Standing, Parent; public Carrier On; public Vector3 Scale = Vector3.One;
	/// <summary>
	/// It hangs from something and keeps its top up. The monorails' rails run 1.5 metres above every train, but the tracks of some cars have
	/// them the other way up. As the data has it they ride upside down, which is not how the game looks (user report 2026-12-17).
	/// </summary>
	public bool Hangs;

	// the same for everybody in a game: it goes by where the thing stands
	double ahead = double.NaN; double Ahead => double.IsNaN( ahead ) ? ahead = Motion.Apart * (Math.Abs( Standing.M41 * 12.9898 + Standing.M42 * 78.233 + Standing.M43 * 37.719 ) % 1) : ahead;

	Matrix4x4 now; double at = double.NaN;
	public Matrix4x4 World( double running )
	{
		if ( running == at ) return now; at = running;
		now = Motion.After( running + Ahead ) * Parent * (On?.World( running ) ?? Matrix4x4.Identity); if ( Hangs && now.M22 < 0 ) now = Matrix4x4.CreateRotationX( MathF.PI ) * now;
		return now = Matrix4x4.CreateScale( Scale ) * now;
	}

	/// <summary>The place, on the carrier, of something that stands in the world.</summary>
	public Matrix4x4 Place( Matrix4x4 world ) => Matrix4x4.Invert( Standing, out var back ) ? world * back : world;
}

/// <summary>A sound a timeline moves along and starts and stops, and the one it leaves behind where it passed (the rails, ringing after the train).</summary>
public sealed class MovingSound
{
	public SoundGraph Sound, Behind; public Carrier Carrier;
	/// <summary>Moments of the timeline. None: it plays throughout.</summary>
	public float? Start, Stop;
	/// <summary>The event of <see cref="Sound"/> that starts <see cref="Behind"/>.</summary>
	public uint Passing;
}

/// <summary>What the timelines of one prefab move.</summary>
public sealed class Timelines
{
	readonly Dictionary<int, Motion> moved = new(); readonly Dictionary<int, Motion> pins = new(); readonly EbxPartition partition; const int Where = -409930682, Transform = -2024647575;   // BlueprintTransform, Transform
	Timelines( EbxPartition p ) => partition = p;

	public Motion Of( EbxObject o ) => moved.GetValueOrDefault( o.Index );

	/// <summary>Null when nothing in the prefab moves by itself. A thing both turned and on a timeline goes by whichever the file has first.</summary>
	public static Timelines Read( EbxPartition p, PrefabWiring wiring )
	{
		Timelines result = null; List<EbxObject> links = null, wires = null; PrefabLogic logic = null;
		foreach ( var raw in p.Objects )
		{
			if ( raw?.Type == "SimpleRotationEntityData" && (logic ??= new( p, wiring )).Runs( raw ) )
			{
				foreach ( var l in links ??= p.Root.List( "LinkConnections" ).OfType<EbxObject>().ToList() )
					if ( p.Resolve( l["Source"] ) == raw && p.Resolve( l["Target"] ) is { } thing && thing.Fields.ContainsKey( "BlueprintTransform" ) && Motion.Turning( p, raw, wiring?.Set( thing ) ?? thing ) is { } turning ) (result ??= new( p )).moved.TryAdd( thing.Index, turning );
				continue;
			}
			if ( raw?.Type != "TimelineEntityData" || !raw.Get<bool>( "Looping" ) || !(logic ??= new( p, wiring )).Runs( raw ) || logic.Held( raw, "Looping" ) is not true ) continue;
			float end = logic.Held( raw, "EndTime" ) as float? ?? 0, rate = logic.Held( raw, "PlaybackRate" ) as float? ?? 1; if ( end <= 0 || p.Resolve( raw["TimelineData"] ) is not { } data ) continue;
			links ??= p.Root.List( "LinkConnections" ).OfType<EbxObject>().ToList(); wires ??= p.Root.List( "PropertyConnections" ).OfType<EbxObject>().ToList();
			var timeline = new LoopTimeline { Length = end, Rate = rate };
			// a locator the whole timeline is laid out from
			var origin = wires.Where( w => p.Resolve( w["Target"] ) == raw ).Select( w => p.Resolve( w["Source"] ) ).FirstOrDefault( o => o?.Type == "LocatorEntityData" ) is { } locator ? Transforms.LinearTransform( locator.Get<EbxObject>( "Transform" ) ) : Matrix4x4.Identity;
			void Walk( EbxObject track, EbxObject entity, int depth )
			{
				if ( track is null || depth > 8 ) return;
				if ( track.Type == "EntityTrackData" ) entity = links.Where( l => p.Resolve( l["Source"] ) == track ).Select( l => p.Resolve( l["Target"] ) ).FirstOrDefault( o => o is not null );
				if ( track.Fields.ContainsKey( "LayerTracks" ) && Motion.Read( p, track, timeline, origin ) is { } motion )
				{
					result ??= new( p ); result.pins[motion.Pin] = motion; int to = Convert.ToInt32( track["TargetPinId"] ?? 0 );
					if ( entity is not null && to is Where or Transform ) result.moved[entity.Index] = motion;
					foreach ( var w in wires ) if ( Convert.ToInt32( w["SourceFieldId"] ) == motion.Pin && p.Resolve( w["Source"] ) == raw && Convert.ToInt32( w["TargetFieldId"] ) == Where && p.Resolve( w["Target"] ) is { } thing ) result.moved[thing.Index] = motion;
				}
				foreach ( var c in track.List( "Children" ) ) Walk( p.Resolve( c ), entity, depth + 1 );
			}
			foreach ( var c in data.List( "Children" ) ) Walk( p.Resolve( c ), null, 0 );
		}
		return result;
	}

	/// <summary>The sounds that go along. The timeline's pins carry a place into them, its events start and stop them.</summary>
	public IEnumerable<(MovingSound Sound, Motion Motion)> Sounds( FrostbiteFileSystem fs )
	{
		var p = partition; var wires = p.Root.List( "PropertyConnections" ).OfType<EbxObject>().ToList(); var events = p.Root.List( "EventConnections" ).OfType<EbxObject>().ToList();
		static uint Event( object e ) => unchecked( (uint)Convert.ToInt32( (e as EbxObject)?["Id"] ?? 0 ) );
		SoundGraph Patch( EbxObject sound ) => sound?["Sound"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? SoundGraph.Read( fs, n ) : null;
		foreach ( var w in wires )
		{
			if ( p.Resolve( w["Source"] ) is not { Type: "TimelineEntityData" } timeline || p.Resolve( w["Target"] ) is not { Type: "SoundEntityData" } sound || Convert.ToInt32( w["TargetFieldId"] ) != Transform ) continue;
			if ( !pins.TryGetValue( Convert.ToInt32( w["SourceFieldId"] ), out var motion ) || Patch( sound ) is not { } patch ) continue;
			var s = new MovingSound { Sound = patch };
			foreach ( var e in events )
			{
				if ( p.Resolve( e["Source"] ) == timeline && p.Resolve( e["Target"] ) == sound )
				{
					var when = p.Objects.FirstOrDefault( o => o?.Type == "EventTrackData" && unchecked( (uint)Convert.ToInt32( o["SourcePinId"] ) ) == Event( e["SourceEvent"] ) )?.List( "Keyframes" ).OfType<EbxObject>().FirstOrDefault()?["Time"];
					if ( when is null ) continue; if ( Event( e["TargetEvent"] ) == SoundGraph.Start ) s.Start = Convert.ToSingle( when ); else if ( Event( e["TargetEvent"] ) == SoundGraph.Stop ) s.Stop = Convert.ToSingle( when );
				}
				// what the sound says itself, through a sum that takes the place it is at just then
				if ( p.Resolve( e["Source"] ) != sound || p.Resolve( e["Target"] ) is not { } sum ) continue;
				foreach ( var f in events ) if ( p.Resolve( f["Source"] ) == sum && Event( f["TargetEvent"] ) == SoundGraph.Start && Patch( p.Resolve( f["Target"] ) ) is { } behind ) (s.Behind, s.Passing) = (behind, Event( e["SourceEvent"] ));
			}
			// an announcement that only a mission starts stays silent
			if ( s.Start is null ) continue;
			yield return (s, motion);
		}
	}
}
