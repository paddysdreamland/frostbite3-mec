using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

using System.Numerics;

/// <summary>
/// The kinds of logic a character's own prefabs use (Faith's sounds: sound/logic/faith_movement_audio, me_sound/character/faith_emotes,
/// audioenvironmentraycast_pf; mapped 2026-12-20, C:\FrostbitePort\reference\faith_map\sound\SOUND_MAP.md). The character they stand for
/// is the host's: its animation game states, the top prefab's interface fields, its camera, its rays and its mixers come through the
/// hooks below. Values are in the game's frame (metres; x, y up, z forward), as all of this graph is.
/// Ours, said plainly: what a float cache sends when it stores (OnValueChanged when the value changed); a closed property gate holds the
/// last value it let through; a property cast gives the number of what it is given; a transform blend is the weighted mean of its two;
/// an audio raycast calculation averages its rays' distances by their weights with a missed ray counting its full length, gives the share of
/// rays that hit, and the material of its nearest hit - its formulas are the engine's, not traced.
/// </summary>
public sealed partial class LogicGraph
{
	/// <summary>A character's animation game state by its name ("MovementSystem.HasFloor"): bool, int, float or a position.</summary>
	public Func<string, object> AntState;
	/// <summary>The name of an animation asset (a game state) by its id, as the package has it.</summary>
	public Func<Guid, string> AntName;
	/// <summary>A field of the top prefab's interface, given by its host (null: as the data has it).</summary>
	public Func<int, object> Given;
	/// <summary>An output of a mixer the logic reads (null: nothing).</summary>
	public Func<Node, int, object> Mixed;
	/// <summary>The character's camera, in the game's frame: what a game's camera-transform entity gives out (<see cref="GameProfile.LogicOutput"/>).</summary>
	public Func<Matrix4x4?> CameraAt;
	/// <summary>A ray from one point to another (game metres): what it hits, if anything.</summary>
	public Func<Vector3, Vector3, RayHit?> Cast;
	/// <summary>A surface by its material number (what a ray hit): its sound material and how much sound it throws back (null: not known).</summary>
	public Func<int, PhysicsMaterial> MaterialOf;
	/// <param name="Material">the physics material's index (what it throws back)</param>
	/// <param name="Sound">the surface's sound material number, where the host knows it itself; -1: the physics material's own</param>
	public readonly record struct RayHit( float Distance, int Material, Vector3 Position, Vector3 Normal, int Sound = -1 );
	/// <summary>What a RayCast entity found: its Result, as an audio raycast calculation reads it.</summary>
	public sealed record RayResult( bool Hit, float Distance, int Material, Vector3 Position, Vector3 Normal, float Length, int Sound = -1 );

	static readonly int OnCalculate = Id( "OnCalculate" ), OnValueChanged = Id( "OnValueChanged" ), InValue = Id( "InValue" ), CacheIt = 2089019715,
		TriggerOnce = Id( "TriggerOnce" ), RaycastUpdated = Id( "RaycastUpdated" ), RayStart = 739981334, RayStop = 1500694105, RayGo = -222140518,
		ResultId = Id( "Result" ), HitPosition = Id( "HitPosition" ), HitNormal = Id( "HitNormal" ), AverageDistance = Id( "AverageDistance" ), HitRatio = Id( "HitRatio" ),
		RayMaterial = -2057089833, InputSelect = Id( "InputSelect" ), ActiveId = Id( "Active" ), TransformOutId = Id( "TransformOut" ), OutId = Id( "Out" );

	/// <summary>Values some kinds keep: float caches, gates, hubs, sums worked out on an event, what each ray found.</summary>
	readonly Dictionary<Node, object> held = new();
	readonly Dictionary<Node, RayResult> found = new();
	List<Node> castEveryUpdate; Dictionary<int, List<(Node Node, int Event, bool Enter)>> byTag;

	/// <summary>A conversation spoke: which, and its lines; the host says <see cref="Finished"/> when they are over (the emotes' cool-downs wait for it).</summary>
	public Action<Node, List<Line>> Spoke;
	public void Finished( Node conversation ) => Fire( conversation, Id( "Finished" ) );

	/// <summary>The fields something is given along the property connections (the parameters a sound entity hands its patch).</summary>
	public IEnumerable<int> FieldsInto( Node n ) => values.Keys.Where( k => k.Item1 == n ).Select( k => k.Item2 );

	/// <summary>The top prefab (the one loaded) and its interface.</summary>
	public Instance Top => Instances.FirstOrDefault();

	/// <summary>An event into the top prefab through its interface, as its blueprint would send it.</summary>
	public void Send( int ev ) { if ( Top?.Face is { } face ) Fire( face, ev ); }

	/// <summary>An animation tag of the character began or ended (an FbTagAsset's FbTagId): the AntEvent entities' events for it.</summary>
	public void Tagged( int tag, bool enter )
	{
		if ( byTag is null )
		{
			byTag = new();
			foreach ( var n in Nodes.Where( n => n.Type == "AntEventEntityData" ) )
				foreach ( var (list, on) in new[] { ("OnEnterEvents", true), ("OnLeaveEvents", false) } )
					foreach ( var e in n.Data.List( list ).OfType<EbxObject>() )
					{
						int id = Convert.ToInt32( e["TagId"] ?? 0 ), ev = Convert.ToInt32( (e["Event"] as EbxObject)?["Id"] ?? 0 );
						if ( !byTag.TryGetValue( id, out var to ) ) byTag[id] = to = new(); to.Add( (n, ev, on) );
					}
		}
		if ( byTag.TryGetValue( tag, out var them ) ) foreach ( var (n, ev, on) in them ) if ( on == enter ) Fire( n, ev );
	}

	/// <summary>Each update: the rays that cast all the time (a RayCast entity whose ContinuousUpdate is on), and what they say.</summary>
	public void CastRays()
	{
		castEveryUpdate ??= Nodes.Where( n => n.Type == "RayCastEntityData" ).ToList();
		foreach ( var r in castEveryUpdate ) if ( Get( r, Id( "ContinuousUpdate" ) ) is true ) { Shoot( r ); Fire( r, RaycastUpdated ); }
	}

	static float Num( object v ) => v switch { float f => f, double d => (float)d, int i => i, bool b => b ? 1 : 0, string t => float.TryParse( t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x ) ? x : 0, IConvertible c => Convert.ToSingle( c ), _ => 0 };
	static Matrix4x4 Frame( object v ) => v switch { Matrix4x4 m => m, EbxObject o => Transforms.LinearTransform( o ), _ => Matrix4x4.Identity };
	static Vector3 Vec( object v ) => v switch { Vector3 x => x, Matrix4x4 m => m.Translation, EbxObject o when o.Fields.ContainsKey( "x" ) => new( o.Get<float>( "x" ), o.Get<float>( "y" ), o.Get<float>( "z" ) ), _ => default };

	bool OutputMore( Node s, int field, int depth, out object v )
	{
		v = null;
		switch ( s.Type )
		{
			case "ReadAntGameStateEntityData":
			{
				foreach ( var o in s.Data.List( "AntGameStates" ).Select( s.In.Part.Resolve ).Where( o => o is not null ) )
					if ( Convert.ToInt32( o["PropertyHash"] ?? 0 ) == field && (o["GameState"] as EbxObject)?["AssetGuid"] is Guid id && AntName?.Invoke( id ) is { } name ) { v = AntState?.Invoke( name ); return true; }
				return true;
			}
			case "MathEntityData" when s.Data.Get<bool>( "EvaluateOnEvent" ) && held.TryGetValue( s, out var was ): v = was; return true;
			case "FloatCacheEntityData": v = held.TryGetValue( s, out var cached ) ? cached : (held[s] = Num( Get( s, InValue, depth + 1 ) ?? s.Data["InValue"] )); return true;
			case "PropertyGateEntityData":
			{
				// XOut gives XIn while the gate is open, and what it last let through while shut
				var s2 = Of( s ); string kind = new[] { "Bool", "Int", "Float", "Vec3", "Vec4", "Transform" }.FirstOrDefault( k => Id( k + "Out" ) == field ); if ( kind is null ) return true;
				// open: a change of the input goes out (the game pushes changes; here the input as it is now, but on opening without
				// WritePropertyOnOpenGate the old value stays until the input differs from what it was when the gate opened)
				if ( s2.On )
				{
					var now = Get( s, Id( kind + "In" ), depth + 1 );
					if ( openedWith.TryGetValue( s, out var first ) ) { if ( first is null ) openedWith[s] = first = now ?? Own( s, Id( kind + "In" ) ); if ( Equals( first, now ?? Own( s, Id( kind + "In" ) ) ) ) { v = held.GetValueOrDefault( s ) ?? Own( s, Id( kind + "In" ) ); return true; } openedWith.Remove( s ); }
					v = now; held[s] = v;
				}
				else v = held.GetValueOrDefault( s ) ?? Own( s, Id( kind + "In" ) );
				return true;
			}
			case "PropertyCastEntityData":
			{
				// the first connected of BoolValue, IntValue, FloatValue (the game's order, 14312dd20) cast to each output: CastToInt truncates
				// toward zero, CastToBool is "not 0", CastToFloat the number (1431363b0)
				float x = 0f; foreach ( var k in new[] { "BoolValue", "IntValue", "FloatValue" } ) if ( values.ContainsKey( (s, Id( k )) ) ) { x = Num( Get( s, Id( k ), depth + 1 ) ); break; }
				v = field == CastToInt ? (int)x : field == CastToBool ? x != 0 : x; return true;
			}
			case "MixerEntityData": v = Mixed?.Invoke( s, field ); return true;
			case "TransformHubEntityData" or "FloatHubEntityData" or "Vec3HubEntityData":
			{
				if ( s.Data.Get<bool>( "SelectOnEvent" ) ) { v = held.GetValueOrDefault( s ); return true; }
				v = Hub( s, depth ); return true;
			}
			case "TransformBlendEntityData":
			{
				// the game's (143139ad0): with BlendValue2 not connected and 0, BlendValue alone is the share of In2; else the two weigh
				// against each other (a share of b / (a + b)), one of them below 0.0001 gives the other input, both below keeps the last
				var a = Frame( Get( s, Id( "In1" ), depth + 1 ) ?? s.Data["In1"] ); var b = Frame( Get( s, Id( "In2" ), depth + 1 ) ?? s.Data["In2"] );
				float wa = Num( Get( s, Id( "BlendValue" ), depth + 1 ) ?? s.Data["BlendValue"] ), wb = Num( Get( s, Id( "BlendValue2" ), depth + 1 ) ?? s.Data["BlendValue2"] );
				const float Least = 1e-4f; bool second = values.ContainsKey( (s, Id( "BlendValue2" )) );
				Matrix4x4 m;
				if ( !second && wb < Least ) m = Blend( a, b, Math.Clamp( wa, 0, 1 ) );
				else if ( wa < Least ) { if ( wb >= Least ) m = b; else { v = held.GetValueOrDefault( s ) ?? a; return true; } }
				else if ( wb < Least ) m = a;
				else m = Blend( a, b, Math.Clamp( wb / (wa + wb), 0, 1 ) );
				held[s] = m; v = m; return true;
			}
			case "TransformSplitterEntityData":
			{
				var m = Frame( Get( s, Id( "Transform" ), depth + 1 ) );
				v = field == Id( "Trans" ) ? m.Translation : field == Id( "Right" ) ? new Vector3( m.M11, m.M12, m.M13 ) : field == Id( "Up" ) ? new Vector3( m.M21, m.M22, m.M23 ) : field == Id( "Forward" ) ? new Vector3( m.M31, m.M32, m.M33 ) : null;
				return true;
			}
			case "Vec3SplitterEntityData": { var x = Vec( Get( s, Id( "In" ), depth + 1 ) ); v = field == Id( "X" ) ? x.X : field == Id( "Y" ) ? x.Y : field == Id( "Z" ) ? x.Z : null; return true; }
			case "EulerTransformEntityData": { var m = Matrix4x4.Identity; m.Translation = Vec( Get( s, Id( "Trans" ), depth + 1 ) ?? s.Data["Trans"] ); v = m; return true; }
			case "TransformBuilderEntityData":
			{
				var m = Matrix4x4.Identity; m.Translation = Vec( Get( s, Id( "Trans" ), depth + 1 ) ?? s.Data["Trans"] ); v = m; return true;
			}
			case "TransformMultiplierEntityData": v = Frame( Get( s, Id( "In1" ), depth + 1 ) ?? s.Data["In1"] ) * Frame( Get( s, Id( "In2" ), depth + 1 ) ?? s.Data["In2"] ); return true;
			case "RaycastDirectionEntityData":
			{
				var (from, to) = Aim( s, depth ); v = field == RayStart ? from : field == RayStop ? to : null; return true;
			}
			case "RayCastEntityData":
			{
				var r = found.GetValueOrDefault( s ); v = field == ResultId ? r : field == HitPosition ? r?.Position : field == HitNormal ? r?.Normal : null; return true;
			}
			case "AudioRaycastCalculationEntityData": v = Calculate( s, field, depth ); return true;
		}
		return false;
	}

	object Hub( Node s, int depth )
	{
		int pick = (int)Num( Get( s, InputSelect, depth + 1 ) ?? s.Data["InputSelect"] );
		// its inputs In0 / In1 / In2 ... by the data's own numbering (raycast #28: In0 = 193450866, In1, In2, In3)
		return Get( s, Id( "In" + pick ), depth + 1 );
	}

	/// <summary>
	/// A RaycastDirection's ray: from its transform's position, turned by its horizontal angle about up (negative to the left: the
	/// ForwardLeft ray is -45) and its vertical angle (90 up, -90 down), its distance long. A locked turn does not follow the transform's.
	/// </summary>
	(Vector3 From, Vector3 To) Aim( Node s, int depth )
	{
		var m = Frame( Get( s, Id( "Transform" ), depth + 1 ) ?? s.Data["Transform"] );
		float yaw = Num( Get( s, Id( "RayHorizontalAngle" ), depth + 1 ) ?? s.Data["RayHorizontalAngle"] ) * MathF.PI / 180;
		float pitch = Num( Get( s, Id( "RayVerticalAngle" ), depth + 1 ) ?? s.Data["RayVerticalAngle"] ) * MathF.PI / 180;
		float length = Num( Get( s, Id( "RayDistance" ), depth + 1 ) ?? s.Data["RayDistance"] );
		bool lockYaw = (Get( s, Id( "LockHorizontalRotation" ), depth + 1 ) ?? s.Data["LockHorizontalRotation"]) is true;
		var forward = lockYaw ? Vector3.UnitZ : new Vector3( m.M31, 0, m.M33 ); if ( forward.LengthSquared() < 1e-8f ) forward = Vector3.UnitZ; forward = Vector3.Normalize( forward );
		var right = Vector3.Cross( Vector3.UnitY, forward );   // the game's right of a forward, with y up
		var level = forward * MathF.Cos( yaw ) + right * MathF.Sin( yaw );
		var dir = level * MathF.Cos( pitch ) + Vector3.UnitY * MathF.Sin( pitch );
		return (m.Translation, m.Translation + dir * length);
	}

	void Shoot( Node ray )
	{
		Vector3 from = Vec( Get( ray, Id( "Start" ) ) ), to = Vec( Get( ray, Id( "Stop" ) ) ); float length = Vector3.Distance( from, to );
		found[ray] = Cast?.Invoke( from, to ) is { } hit ? new RayResult( true, hit.Distance, hit.Material, hit.Position, hit.Normal, length, hit.Sound ) : new RayResult( false, length, 0, to, default, length );
	}

	/// <summary>
	/// An audio raycast calculation, the game's way (1439d92a0): over the rays that have a result, a hit counts only within the ray's
	/// RayMaxDistanceLimit when that is on; a miss counts as the limit (when on) or its own length. HitRatio = hit weights / all weights;
	/// Indooriness = HitRatio ^ IndoorinessExponentiality, times MaxIndoorinessModifierRayValue when that ray (EnableMaxIndoorinessModifierRay)
	/// missed, held to 0..1; AverageDistance = weighted distances / all weights; the material is the most common MaterialSoundId over ALL
	/// the rays (a miss counts as 0; a tie keeps the last); the reflection output (0xb2eabb0a) = the hits' ReflectionCoefficient weighted over
	/// the hit weights (1439d0c30 / 143282b80: both from the hit material's own property list). Not here: the averaging over
	/// NumberOfAccumulationFrames (0 in all the data).
	/// </summary>
	object Calculate( Node s, int field, int depth )
	{
		float sum = 0, weights = 0, hits = 0, thrown = 0; bool modifierHit = true; int index = 0, modifier = Convert.ToInt32( s.Data["MaxIndoorinessModifierRayIndex"] ?? 0 ); var kinds = new List<int>();
		foreach ( var r in s.Data.List( "InputRaysProperties" ).OfType<EbxObject>() )
		{
			int i = index++; if ( Get( s, Id( r["RayName"]?.ToString() ?? "" ), depth + 1 ) is not RayResult got ) continue; float w = r.Get<float>( "RayWeight", 1 );
			bool limited = r.Get<bool>( "RayMaxDistanceLimitEnabled" ); float most = r.Get<float>( "RayMaxDistanceLimit" ); bool hit = got.Hit && (!limited || got.Distance <= most);
			weights += w; sum += w * (hit ? got.Distance : limited ? most : got.Length); if ( hit ) hits += w; else if ( i == modifier ) modifierHit = false;
			var what = hit ? MaterialOf?.Invoke( got.Material ) : null; if ( hit ) thrown += w * (what?.Reflection ?? 0);
			kinds.Add( !hit ? 0 : got.Sound >= 0 ? got.Sound : what?.Sound ?? 0 );
		}
		float ratio = weights > 1e-6f ? hits / weights : 0f;
		if ( field == AverageDistance ) return weights > 1e-6f ? sum / weights : 0f;
		if ( field == HitRatio ) return ratio;
		if ( field == Reflection ) return hits > 1e-6f ? thrown / hits : 0f;
		if ( field == Indooriness )
		{
			float e = s.Data.Get<float>( "IndoorinessExponentiality", 1 ), x = e != 1 ? MathF.Pow( ratio, e ) : ratio;
			if ( s.Data.Get<bool>( "EnableMaxIndoorinessModifierRay" ) && !modifierHit ) x *= s.Data.Get<float>( "MaxIndoorinessModifierRayValue", 1 );
			return Math.Clamp( x, 0f, 1f );
		}
		if ( field == RayMaterial )
		{
			var top = kinds.GroupBy( k => k ).Select( g => (g.Key, N: g.Count()) ).OrderByDescending( g => g.N ).ToList();
			if ( top.Count > 0 && (top.Count == 1 || top[0].N > top[1].N) ) mostHit[s] = top[0].Key;
			return (float)mostHit.GetValueOrDefault( s );
		}
		return 0f;
	}
	readonly Dictionary<Node, int> mostHit = new();
	readonly Dictionary<Node, object> openedWith = new();
	const int Reflection = unchecked( (int)0xb2eabb0a );   // the reflection output: its name is not known, its hash is the game's
	static readonly int Indooriness = Id( "Indooriness" ), CastToInt = Id( "CastToInt" ), CastToBool = Id( "CastToBool" );
	/// <summary>Two transforms blended: rotations along the shorter way (slerp), positions straight.</summary>
	static Matrix4x4 Blend( Matrix4x4 a, Matrix4x4 b, float t )
	{
		static Quaternion Turn( Matrix4x4 m ) { m.Translation = Vector3.Zero; return Matrix4x4.Decompose( m, out _, out var q, out _ ) ? q : Quaternion.Identity; }
		var m = Matrix4x4.CreateFromQuaternion( Quaternion.Slerp( Turn( a ), Turn( b ), t ) ); m.Translation = Vector3.Lerp( a.Translation, b.Translation, t ); return m;
	}

	void ReceiveMore( Node t, int ev, State s )
	{
		switch ( t.Type )
		{
			case "FloatCacheEntityData" when ev == CacheIt:
			{
				// the game writes OutValue and sends OnValueChanged on every CacheIt, changed or not (143172cc0)
				held[t] = Num( Get( t, InValue ) ?? t.Data["InValue"] ); Fire( t, OnValueChanged ); break;
			}
			case "PropertyGateEntityData":   // the game's (143120bf0): Open opens, ANY other event closes
				{ bool was = s.On; s.On = ev == Open; if ( s.On && !was && !t.Data.Get<bool>( "WritePropertyOnOpenGate" ) ) openedWith[t] = null; else if ( !s.On ) openedWith.Remove( t ); break; }
			case "MathEntityData" when ev == In: held[t] = Sum( t, 0 ); Fire( t, OnCalculate ); break;
			case "FloatHubEntityData" or "Vec3HubEntityData" or "TransformHubEntityData" when ev == In: held[t] = Hub( t, 0 ); Fire( t, Out ); break;
			case "RaycastDirectionEntityData" when ev == TriggerOnce: Fire( t, RayGo ); break;
			case "RayCastEntityData" when ev == TriggerOnce: Shoot( t ); Fire( t, RaycastUpdated ); break;
		}
	}
}
