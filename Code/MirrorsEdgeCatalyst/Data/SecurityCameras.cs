using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// A security camera on its pole (objects/props/missionitem/securitycamera01/pf_securitycamera_*), as its prefab has it. At rest the head
/// points as the zone sets it (the world's interface gives every camera its own StartTransform). Within the prefab's sphere (87.5 m) its
/// look-at entity is on; once the player stands in the head's scan volume (a six-sided prism before and below the lens, which turns
/// with the head) and the lens sees them, it follows them at RotationSpeed degrees a second, says it is scanning, and after the scan
/// delay (4 s) says they are clear, or that they are wanted, by the city alert's word (before the story: clear). Losing sight of them it
/// turns back to its preset as fast. The head (body and status lamp) is drawn by the mount's controller, not placed as static.
/// Its looks: each state has a timeline, played while the head's own condition for it holds (a MathEntity over the flags it keeps:
/// alive, wanted by the city alert, in sight, scanning, cleared, alarm): the glow of the body and of the status lamp (EmissiveColor),
/// the small blue light and how bright it is. While it sees the player a sequence sends its alarm patch a beep twice in half a second.
/// After the verdict it stops following and turns back to its preset until it has lost sight of them and found them again.
/// Not read yet: the lens flares, the light cones, the glove disruptor, the alarm and drone investigation.
/// </summary>
public sealed class SecurityCamera
{
	/// <summary>Where the base prefab stands, metres, Y up.</summary>
	public Matrix4x4 Transform;
	/// <summary>The head at rest in the prefab: its preset turned about the pole's top.</summary>
	public Matrix4x4 Rest;
	public float Reach, Speed, BackSpeed, SightDelay = 0.5f, ScanDelay = 4, Cooldown = 1;
	/// <summary>The scan volume in the head's axes: the outline (x, z) and its floor and height.</summary>
	public Vector2[] Outline = []; public float Floor, Height;
	/// <summary>What the head is made of, each where it sits on the head.</summary>
	public (string Blueprint, Matrix4x4 Local)[] Head = [];
	/// <summary>The patch the voice goes through, its asset parameter, and the three lines.</summary>
	public string Speaker, Scanning, Clear, Wanted, Turning; public uint SpeakerAsset;
	/// <summary>The head's prefab reference, by index, so the layer walk leaves its parts to the controller.</summary>
	public int HeadIndex = -1;
	/// <summary>The head's small light, where it sits on the head; the beeping: patch, event, its moments in the loop and the loop.</summary>
	public LightPlacement? Light; public string Beeper; public uint BeepEvent; public float[] BeepTimes = []; public float BeepLoop = 0.5f;
	/// <summary>Which of <see cref="Head"/> the body is (its glow and the lamp's are set apart).</summary>
	public int BodyPart = -1, LampPart = -1;
	public Look[] Looks = [];

	/// <summary>What the head's logic goes by.</summary>
	public enum Role { Unknown, Wanted, Calm, Seen, Scanning, Cleared, Alarm }

	/// <summary>One state's look: the condition it plays under, and what its timeline sets.</summary>
	public sealed class Look
	{
		public (string Op, int Result, int A, int B, Role Input)[] When = []; public float Length = 1; public bool Loop;
		public bool? Light; public FbKeyCurve Intensity, Dimmer; public (float Time, Vector3 Colour)[] Body, Lamp;
		/// <summary>Whether its condition holds now.</summary>
		public bool Holds( Func<Role, bool> flag )
		{
			var r = new bool[16];
			foreach ( var (op, result, a, b, input) in When )
				switch ( op )
				{
					case "InputB": r[result] = flag( input ); break;
					case "ConstB": r[result] = a != 0; break;
					case "NotB": r[result] = !r[a]; break;
					case "AndB": r[result] = r[a] && r[b]; break;
					case "OrB": r[result] = r[a] || r[b]; break;
					case "Return": return r[result];   // Param1 is the type (1 a bool, 4 a float), the register is Result
				}
			return false;
		}
		/// <summary>A colour track at a moment: straight from key to key (ours), held before the first and after the last.</summary>
		public static Vector3? At( (float Time, Vector3 Colour)[] keys, float t )
		{
			if ( keys is null || keys.Length == 0 ) return null; if ( t <= keys[0].Time ) return keys[0].Colour;
			for ( int i = 1; i < keys.Length; i++ ) if ( t <= keys[i].Time ) { var (a, b) = (keys[i - 1], keys[i]); float w = b.Time - a.Time; return Vector3.Lerp( a.Colour, b.Colour, w <= 0 ? 1 : (t - a.Time) / w ); }
			return keys[^1].Colour;
		}
	}

	static int Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	static readonly int BlueprintTransform = Id( "BlueprintTransform" ), Transform_ = Id( "Transform" ), Enabled = Id( "Enabled" ), In = Id( "In" ), OnEnter = Id( "OnEnter" ),
		SetTrue = Id( "SetTrue" ), OnTrue = Id( "OnTrue" ), OnFalse = Id( "OnFalse" ), Play = Id( "Play" ), Start = Id( "Start" ), Intensity = Id( "Intensity" ), Dimmer = Id( "Dimmer" ), Enable = Id( "Enable" ), Disable = Id( "Disable" );

	static readonly ConcurrentDictionary<string, SecurityCamera> known = new( StringComparer.OrdinalIgnoreCase );
	static readonly SecurityCamera None = new();

	/// <summary>The camera a prefab is, placed where it stands with the values given to it; null for anything else.</summary>
	public static SecurityCamera Read( FrostbiteFileSystem fs, string prefab, EbxPartition p, Matrix4x4 parent, Dictionary<int, object> given )
	{
		if ( p?.Root is null || !p.Objects.Any( o => o?.Type == "PamLookAtPlayerTransformEntityData" ) ) return null;
		var template = known.GetOrAdd( prefab, _ => { try { return Make( fs, p ) ?? None; } catch { return None; } } );
		if ( template == None ) return null;
		var placed = template.Copy(); placed.Transform = parent;
		// the preset the zone gives, through the prefab's interface into the head's rest
		if ( template.startField != 0 && given?.GetValueOrDefault( template.startField ) is EbxObject start ) placed.Rest = Transforms.LinearTransform( start ) * template.pivot;
		return placed;
	}

	int startField; Matrix4x4 pivot = Matrix4x4.Identity;

	SecurityCamera Copy() => new() { Rest = Rest, Reach = Reach, Speed = Speed, BackSpeed = BackSpeed, SightDelay = SightDelay, ScanDelay = ScanDelay, Cooldown = Cooldown, Outline = Outline, Floor = Floor, Height = Height, Head = Head,
		Speaker = Speaker, Scanning = Scanning, Clear = Clear, Wanted = Wanted, Turning = Turning, SpeakerAsset = SpeakerAsset, HeadIndex = HeadIndex, startField = startField, pivot = pivot,
		Light = Light, Beeper = Beeper, BeepEvent = BeepEvent, BeepTimes = BeepTimes, BeepLoop = BeepLoop, BodyPart = BodyPart, LampPart = LampPart, Looks = Looks };

	static string Named( FrostbiteFileSystem fs, object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
	static List<(EbxObject From, int Out, EbxObject To, int In)> Wires( EbxPartition p, string kind, bool events = false ) => p.Root.List( kind ).OfType<EbxObject>().Select( c => (p.Resolve( c["Source"] ),
		events ? Convert.ToInt32( (c["SourceEvent"] as EbxObject)?["Id"] ?? 0 ) : Convert.ToInt32( c["SourceFieldId"] ?? 0 ), p.Resolve( c["Target"] ),
		events ? Convert.ToInt32( (c["TargetEvent"] as EbxObject)?["Id"] ?? 0 ) : Convert.ToInt32( c["TargetFieldId"] ?? 0 )) ).Where( c => c.Item1 is not null && c.Item3 is not null ).ToList();

	static SecurityCamera Make( FrostbiteFileSystem fs, EbxPartition p )
	{
		var values = Wires( p, "PropertyConnections" ); var links = Wires( p, "LinkConnections" );
		var look = p.Objects.First( o => o?.Type == "PamLookAtPlayerTransformEntityData" ); var face = p.Resolve( p.Root["Interface"] );
		var c = new SecurityCamera { Speed = look.Get<float>( "RotationSpeed", 20 ), BackSpeed = look.Get<float>( "RotationSpeedWhenDontLookingAtPlayer", 20 ) };
		c.Reach = p.Objects.Where( o => o?.Type == "PamAreaTriggerData" ).SelectMany( t => links.Where( l => l.From == t && l.To.Type == "SphereData" ) ).Select( l => l.To.Get<float>( "Radius" ) ).DefaultIfEmpty( 87.5f ).Max();
		// the rest: the interface's start transform times the pole's top (a transform multiplier fed by the interface)
		var multiply = values.FirstOrDefault( v => v.From == face && v.To.Type == "TransformMultiplierEntityData" );
		if ( multiply.To is { } m )
		{
			c.startField = multiply.Out; c.pivot = Transforms.LinearTransform( m.Get<EbxObject>( "In2" ) );
			var own = (face?.List( "Fields" ).OfType<EbxObject>().FirstOrDefault( f => Convert.ToInt32( f["Id"] ?? 0 ) == multiply.Out )?["Value"]) as EbxObject;
			c.Rest = (own is not null ? Transforms.LinearTransform( own ) : Matrix4x4.Identity) * c.pivot;
		}
		// the head: the prefab reference whose transform something drives
		var head = values.Where( v => v.To.Type == "SpatialPrefabReferenceObjectData" && v.In == BlueprintTransform ).Select( v => v.To ).FirstOrDefault();
		if ( head is null || Named( fs, head["Blueprint"] ) is not { } headName || fs.ReadEbx( headName ) is not { Root: not null } q ) return null;
		c.HeadIndex = head.Index; c.Turning = values.Where( v => v.To.Type == "SoundEntityData" && v.In == Transform_ ).Select( v => Named( fs, v.To["Sound"] ) ).FirstOrDefault( n => n is not null );
		ReadHead( fs, c, q );
		return c.Head.Length == 0 ? null : c;
	}

	static void ReadHead( FrostbiteFileSystem fs, SecurityCamera c, EbxPartition q )
	{
		var values = Wires( q, "PropertyConnections" ); var links = Wires( q, "LinkConnections" ); var events = Wires( q, "EventConnections", true ); var face = q.Resolve( q.Root["Interface"] );
		// what the head is: the objects in it, where they sit (driven ones at the head's own place)
		c.Head = q.Root.List( "Objects" ).Select( q.Resolve ).Where( o => o?.Type == "ObjectReferenceObjectData" && Named( fs, o["Blueprint"] ) is not null )
			.Select( o => (Named( fs, o["Blueprint"] ), values.Any( v => v.To == o && v.In == BlueprintTransform ) ? Matrix4x4.Identity : Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) )) ).ToArray();
		// the scan volume: the trigger's shape, in the trigger's own place
		var trigger = q.Objects.FirstOrDefault( o => o?.Type == "PamAreaTriggerData" );
		var shape = trigger is null ? null : links.FirstOrDefault( l => l.From == trigger && l.To.Type == "VolumeVectorShapeData" ).To;
		if ( shape is not null )
		{
			var at = Transforms.LinearTransform( trigger.Get<EbxObject>( "Transform" ) );
			var points = shape.List( "Points" ).OfType<EbxObject>().Select( v => Vector3.Transform( new Vector3( Convert.ToSingle( v["x"] ), Convert.ToSingle( v["y"] ), Convert.ToSingle( v["z"] ) ), at ) ).ToList();
			c.Outline = points.Select( v => new Vector2( v.X, v.Z ) ).ToArray(); c.Floor = points.Count > 0 ? points.Min( v => v.Y ) : 0; c.Height = shape.Get<float>( "Height", 10 );
		}
		// the delays: from entering to looking, from sight to the verdict, between two "scanning"
		var sight = q.Objects.FirstOrDefault( o => o?.Type == "PamLineOfSightEntityData" );
		foreach ( var e in events.Where( e => e.To.Type == "DelayEntityData" && e.In == In ) )
		{
			float d = e.To.Get<float>( "Delay" );
			if ( e.From == trigger && e.Out == OnEnter ) c.SightDelay = d;
			else if ( e.From == sight && d > 1 ) c.ScanDelay = d;
			else if ( e.From.Type == "EventGateEntityData" && events.Any( f => f.From == e.To && f.To == e.From ) ) c.Cooldown = d;
		}
		// the lines, handed in through the interface as sound assets, and the speaker patch they go through
		foreach ( var f in face?.List( "Fields" ).OfType<EbxObject>() ?? [] )
		{
			if ( Named( fs, f["ValueRef"] ) is not { } wave ) continue; int id = Convert.ToInt32( f["Id"] ?? 0 );
			var into = values.FirstOrDefault( v => v.From == face && v.Out == id && v.To.Type == "SoundEntityData" );
			if ( into.To is null ) continue; c.Speaker ??= Named( fs, into.To["Sound"] ); c.SpeakerAsset = unchecked( (uint)into.In );
			if ( wave.EndsWith( "_scanning", StringComparison.OrdinalIgnoreCase ) ) c.Scanning = wave;
			else if ( wave.EndsWith( "_green", StringComparison.OrdinalIgnoreCase ) ) c.Clear = wave;
			else if ( wave.EndsWith( "_red", StringComparison.OrdinalIgnoreCase ) ) c.Wanted = wave;
		}
		ReadLooks( fs, c, q, values, links, events, sight );
	}

	static void ReadLooks( FrostbiteFileSystem fs, SecurityCamera c, EbxPartition q, List<(EbxObject From, int Out, EbxObject To, int In)> values, List<(EbxObject From, int Out, EbxObject To, int In)> links, List<(EbxObject From, int Out, EbxObject To, int In)> events, EbxObject sight )
	{
		var parts = q.Root.List( "Objects" ).Select( q.Resolve ).Where( o => o?.Type == "ObjectReferenceObjectData" && Named( fs, o["Blueprint"] ) is not null ).ToList();
		c.BodyPart = parts.FindIndex( o => values.Any( v => v.To == o && v.In == BlueprintTransform ) ); c.LampPart = parts.FindIndex( o => o is not null && parts.IndexOf( o ) != c.BodyPart );
		// the light
		if ( q.Objects.FirstOrDefault( o => o?.Type?.EndsWith( "LightEntityData" ) == true ) is { } lamp ) c.Light = Levels.ReadLight( lamp, Matrix4x4.Identity );
		// the beeping: a looping sequence started when it gains sight, its events into a sound
		if ( q.Objects.FirstOrDefault( o => o?.Type == "SequenceEntityData" ) is { } sequence && events.FirstOrDefault( e => e.From == sequence && e.To.Type == "SoundEntityData" ) is { To: not null } beep )
		{
			c.Beeper = Named( fs, beep.To["Sound"] ); c.BeepEvent = unchecked( (uint)beep.In ); static float N( object v, float otherwise ) => v is IConvertible c ? Convert.ToSingle( c ) : otherwise; float scale = N( sequence["PlaybackSpeed"], 1 ) * 1000;   // its times are whole milliseconds
			c.BeepLoop = N( sequence["SequenceLength"], 500 ) / scale;
			c.BeepTimes = sequence.List( "Events" ).OfType<EbxObject>().Where( e => Convert.ToInt32( (e["Event"] as EbxObject)?["Id"] ?? 0 ) == beep.Out ).Select( e => N( e["Time"], 0 ) / scale ).ToArray();
		}
		// the flags, by who sets them: in sight (the sight entity's gain), scanning (a delay after the gain), the verdict's two sides
		int gained = sight is null ? 0 : events.Where( e => e.From == sight && e.To.Type == "SequenceEntityData" && e.In == Start ).Select( e => e.Out ).FirstOrDefault();
		var verdict = events.Where( e => e.From.Type == "DelayEntityData" && e.To.Type == "CompareBoolEntityData" && events.Any( f => f.From == sight && f.Out == gained && f.To == e.From ) ).Select( e => e.To ).FirstOrDefault( v => events.Any( e => e.From == v && e.To.Type == "SoundEntityData" ) );
		Role RoleOf( EbxObject who )
		{
			if ( who is null ) return Role.Unknown;
			if ( who.Type == "BoolEntityData" )
			{
				var setters = events.Where( e => e.To == who && e.In == SetTrue ).ToList();
				if ( setters.Any( e => e.From == sight && e.Out == gained ) ) return Role.Seen;
				if ( setters.Any( e => e.From.Type == "DelayEntityData" && events.Any( f => f.From == sight && f.Out == gained && f.To == e.From ) ) ) return Role.Scanning;
				if ( setters.Any( e => e.From == verdict && e.Out == OnFalse ) ) return Role.Cleared;
				if ( setters.Any( e => e.From == verdict && e.Out == OnTrue ) ) return Role.Alarm;
			}
			// the two families: wanted by the city alert, or not (each with "not destroyed")
			if ( who.Type == "AndEntityData" )
			{
				var ins = values.Where( v => v.To == who ).Select( v => v.From ).ToList();
				if ( ins.Any( x => x.Type == "SchematicChannelEntityData" ) ) return Role.Wanted;
				if ( ins.Any( x => x.Type == "NotEntityData" && values.Any( v => v.To == x && v.From.Type == "SchematicChannelEntityData" ) ) ) return Role.Calm;
			}
			return Role.Unknown;
		}
		string Op( EbxObject i ) => (i["Code"] is EbxEnum e ? e.Name : i["Code"]?.ToString())?.Replace( "MathOpCode_", "" ) ?? "";
		var looks = new List<Look>();
		foreach ( var tl in q.Objects.Where( o => o?.Type == "TimelineEntityData" ) )
		{
			var compare = events.Where( e => e.To == tl && e.In == Play && e.From.Type == "CompareBoolEntityData" && e.Out == OnTrue ).Select( e => e.From ).FirstOrDefault();
			var math = compare is null ? null : values.FirstOrDefault( v => v.To == compare && v.From.Type == "MathEntityData" ).From; if ( math is null ) continue;
			var look = new Look { Length = tl.Get<float>( "EndTime", 1 ), Loop = tl.Get<bool>( "Looping" ) };
			look.When = (math["Assembly"] as EbxObject)?.List( "Instructions" ).OfType<EbxObject>().Select( i =>
			{
				string op = Op( i ); int a = Convert.ToInt32( i["Param1"] ), b = Convert.ToInt32( i["Param2"] ), result = Convert.ToInt32( i["Result"] );
				var input = op == "InputB" ? RoleOf( values.FirstOrDefault( v => v.To == math && v.In == a ).From ) : Role.Unknown;
				return (op, result, a, b, input);
			} ).ToArray() ?? [];
			if ( q.Resolve( tl["TimelineData"] ) is not { } data ) continue;
			foreach ( var track in data.List( "Children" ).Select( q.Resolve ).Where( x => x is not null ) )
			{
				var target = links.FirstOrDefault( l => l.From == track ).To; if ( target is null ) continue;
				// a shader value: on the body or on the lamp, by which object it is linked from
				int part = target.Type == "ShaderParameterEntityData" ? parts.FindIndex( o => links.Any( l => l.From == o && l.To == target ) ) : -1;
				foreach ( var t in track.List( "Children" ).Select( q.Resolve ).Where( x => x is not null ) )
				{
					int pin = Convert.ToInt32( t["TargetPinNameHash"] ?? 0 );
					if ( t.Type == "ColorTrackData" && part >= 0 )
					{
						var keys = t.List( "Keyframes" ).OfType<EbxObject>().Select( k => (k.Get<float>( "Time" ), k["RGBColor"] is EbxObject v ? new Vector3( Convert.ToSingle( v["x"] ), Convert.ToSingle( v["y"] ), Convert.ToSingle( v["z"] ) ) : Vector3.Zero) ).OrderBy( k => k.Item1 ).ToArray();
						if ( part == c.BodyPart ) look.Body = keys; else if ( part == c.LampPart ) look.Lamp = keys;
					}
					else if ( target.Type.EndsWith( "LightEntityData" ) )
					{
						if ( t.Type == "FloatTrackData" && q.Resolve( t["CurveData"] ) is { } curve ) { if ( pin == Intensity ) look.Intensity = FbKeyCurve.Read( curve ); else if ( pin == Dimmer ) look.Dimmer = FbKeyCurve.Read( curve ); }
						else if ( pin == Enable ) look.Light = true; else if ( pin == Disable ) look.Light = false;
					}
				}
			}
			looks.Add( look );
		}
		c.Looks = looks.ToArray();
	}

	/// <summary>Whether a point in the head's axes is in the scan volume.</summary>
	public bool Inside( Vector3 local )
	{
		if ( Outline.Length < 3 || local.Y < Floor || local.Y > Floor + Height ) return false;
		bool inside = false; for ( int i = 0, j = Outline.Length - 1; i < Outline.Length; j = i++ )
		{
			var (a, b) = (Outline[i], Outline[j]);
			if ( (a.Y > local.Z) != (b.Y > local.Z) && local.X < (b.X - a.X) * (local.Z - a.Y) / (b.Y - a.Y) + a.X ) inside = !inside;
		}
		return inside;
	}
}
