using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

using System.Numerics;

/// <summary>
/// A sub-world's logic, run: its layers and the prefabs placed in them (and theirs), as one graph of entities. Events go along the
/// EventConnections, values are read back along the PropertyConnections, and links (which character, which boxes) are followed along
/// the LinkConnections; into and out of a prefab they go through its interface, by the same field or event id on both sides. What is
/// run: delays, random delays, syncs, splitters, gates, AND gates, random and selected choices, bools, comparisons and sums over them, the time of
/// day and its named intervals, writes into characters' animation game states, timelines (with the events on their tracks, OnStarted, OnLooped, OnFinished at their end and OnStopped when stopped), area triggers round the
/// player, and character spawners. A story flag or a mission's status reads 0: the city before the story. What is not known here stays
/// quiet. Our reading where the data does not say: an AND gate fires once all its inputs have come and then waits for all of them again;
/// a time-of-day query with no MinDelta tells the time every update while it is enabled; an interval's blend is linear over its BlendTime.
/// </summary>
public sealed partial class LogicGraph
{
	public sealed class Node
	{
		public EbxObject Data; public Instance In; public Instance Child; public string Type => Data.Type;
		public override string ToString() => $"{In.Name}#{Data.Index} {Type}";
	}
	public sealed class Instance { public string Name; public EbxPartition Part; public Node Ref, Face; public Matrix4x4 Transform; public Instance Parent; public readonly Dictionary<EbxObject, Node> Nodes = new(); public readonly List<Instance> Layers = new(); }

	/// <summary>What a node works as: its own type, or for a game's copy of a Frostbite type the Frostbite one (<see cref="GameProfile.WorksAs"/>).</summary>
	string KindOf( Node n ) => fs.Profile.WorksAs.TryGetValue( n.Type, out var kind ) ? kind : n.Type;
	/// <summary>Whether a node is of a type or made from it (a game's subclass of it, as <see cref="EbxObject.Kinds"/> has them).</summary>
	static bool Is( Node n, string type ) => n.Data.Kinds is { } kinds ? Array.IndexOf( kinds, type ) >= 0 : n.Type == type;
	readonly Dictionary<string, List<Node>> nodesOf = new();
	/// <summary>The nodes of one type, found the first time they are asked for.</summary>
	public IReadOnlyList<Node> NodesOf( string type ) => nodesOf.TryGetValue( type, out var found ) ? found : nodesOf[type] = Nodes.Where( n => n.Type == type ).ToList();

	public static int Id( string name ) { uint h = 5381; foreach ( var c in name ) h = (h * 33) ^ (byte)c; return (int)h; }
	public static readonly int In = Id( "In" ), Out = Id( "Out" ), Play = Id( "Play" ), Stop = Id( "Stop" ), Pause = Id( "Pause" ), OnStarted = Id( "OnStarted" ), OnStopped = Id( "OnStopped" ), OnFinished = Id( "OnFinished" ),
		OnLooped = Id( "OnLooped" ), OnTrue = Id( "OnTrue" ), OnFalse = Id( "OnFalse" ), SetTrue = Id( "SetTrue" ), SetFalse = Id( "SetFalse" ), Toggle = Id( "Toggle" ), Open = Id( "Open" ), Close = Id( "Close" ),
		Enable = Id( "Enable" ), Disable = Id( "Disable" ), OnEnter = Id( "OnEnter" ), OnLeave = Id( "OnLeave" ), Spawn = Id( "Spawn" ), OnSpawned = Id( "OnSpawned" ), Reset = Id( "Reset" ), Value = Id( "Value" ),
		Bool = Id( "Bool" ), Enabled = Id( "Enabled" ), Apply = Id( "Apply" ), Transform = Id( "Transform" ), Shape = 838548383;
	/// <summary>A comparison's outputs, by name: "A=B", "A!=B", "A<B", "A>B", "A<=B", "A>=B"; every one that holds fires.</summary>
	static readonly int[] Outcomes = [Id( "A=B" ), Id( "A!=B" ), Id( "A<B" ), Id( "A>B" ), Id( "A<=B" ), Id( "A>=B" )];

	readonly FrostbiteFileSystem fs; readonly Random random;
	public readonly List<Node> Nodes = new(); public readonly List<Instance> Instances = new();
	readonly Dictionary<(Node, int), List<(Node To, int In)>> events = new();
	readonly Dictionary<(Node, int), (Node From, int Out)> values = new();
	readonly Dictionary<(Node, int), (Node To, int In)> links = new();
	readonly Dictionary<Node, List<int>> outs = new(); List<Node> compares, triggers;
	/// <summary>When each timeline began playing, to tell which came last.</summary>
	public readonly Dictionary<Node, double> Started = new();
	public double Clock => clock;

	LogicGraph( FrostbiteFileSystem fs, int seed ) { this.fs = fs; random = new( seed ); }

	string Named( object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
	/// <summary>The EBX file a pointer names (a sound patch, a dialog wave, a blueprint).</summary>
	public string NameOf( object pointer ) => Named( pointer );

	/// <summary>The logic of a sub-world, standing where it stands.</summary>
	public static LogicGraph Load( FrostbiteFileSystem fs, string world, Matrix4x4 transform, int seed = 0 )
	{
		var g = new LogicGraph( fs, seed ); if ( fs.ReadEbx( world ) is not { Root: not null } p ) return g;
		var top = g.Make( world, p, transform, null, null, 0 );
		// its layers: their things are addressed from the world's own connections
		foreach ( var o in p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" && !o.Get<bool>( "Excluded" ) ) )
			if ( g.Named( o["Blueprint"] ) is { } layer && fs.ReadEbx( layer ) is { Root: not null } l ) top.Layers.Add( g.Make( layer, l, Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * transform, top, null, 1 ) );
		foreach ( var i in g.Instances.ToList() ) g.Wire( i );
		return g;
	}

	Instance Make( string name, EbxPartition p, Matrix4x4 transform, Instance parent, Node reference, int depth )
	{
		var i = new Instance { Name = name[(name.LastIndexOf( '/' ) + 1)..], Part = p, Transform = transform, Parent = parent, Ref = reference }; Instances.Add( i );
		foreach ( var o in p.Objects.Where( o => o is not null ) ) { var n = new Node { Data = o, In = i }; i.Nodes[o] = n; Nodes.Add( n ); }
		if ( p.Resolve( p.Root["Interface"] ) is { } face ) i.Face = i.Nodes[face];
		if ( reference is not null ) reference.Child = i;
		if ( depth > 8 ) return i;
		foreach ( var o in p.Objects.Where( o => o?.Type is "SpatialPrefabReferenceObjectData" or "LogicPrefabReferenceObjectData" or "ReferenceObjectData" or "ObjectReferenceObjectData" && !o.Get<bool>( "Excluded" ) ) )
			if ( Named( o["Blueprint"] ) is { } blueprint && fs.ReadEbx( blueprint ) is { Root: not null } q && q.Root.Type is "SpatialPrefabBlueprint" or "LogicPrefabBlueprint" )
				Make( blueprint, q, Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * transform, i, i.Nodes[o], depth + 1 );
		return i;
	}

	/// <summary>The partition's own connections; a pointer into a layer finds the layer's thing.</summary>
	void Wire( Instance i )
	{
		var p = i.Part;
		Node At( object pointer )
		{
			if ( pointer is EbxPointer { Kind: EbxPointerKind.External } q )
			{
				foreach ( var layer in i.Layers ) if ( layer.Part.Root is not null && layer.Nodes.Keys.FirstOrDefault( o => o.InstanceGuid == q.InstanceGuid && q.InstanceGuid != Guid.Empty ) is { } o ) return layer.Nodes[o];
				return null;
			}
			return p.Resolve( pointer ) is { } inside && i.Nodes.TryGetValue( inside, out var n ) ? n : null;
		}
		foreach ( var c in p.Root.List( "EventConnections" ).OfType<EbxObject>() )
		{
			if ( At( c["Source"] ) is not { } from || At( c["Target"] ) is not { } to ) continue;
			int o = Convert.ToInt32( (c["SourceEvent"] as EbxObject)?["Id"] ?? 0 ), t = Convert.ToInt32( (c["TargetEvent"] as EbxObject)?["Id"] ?? 0 );
			if ( !events.TryGetValue( (from, o), out var list ) ) events[(from, o)] = list = new(); list.Add( (to, t) );
			if ( !outs.TryGetValue( from, out var mine ) ) outs[from] = mine = new(); if ( !mine.Contains( o ) ) mine.Add( o );
		}
		foreach ( var c in p.Root.List( "PropertyConnections" ).OfType<EbxObject>() )
			if ( At( c["Source"] ) is { } from && At( c["Target"] ) is { } to ) values[(to, Convert.ToInt32( c["TargetFieldId"] ?? 0 ))] = (from, Convert.ToInt32( c["SourceFieldId"] ?? 0 ));
		foreach ( var c in p.Root.List( "LinkConnections" ).OfType<EbxObject>() )
			if ( At( c["Source"] ) is { } from && At( c["Target"] ) is { } to ) links.TryAdd( (from, Convert.ToInt32( c["SourceFieldId"] ?? 0 )), (to, Convert.ToInt32( c["TargetFieldId"] ?? 0 )) );
	}

	// ---- links and values

	/// <summary>What a link of a thing ends at, through prefab interfaces.</summary>
	public Node Link( Node n, int field, int depth = 0 )
	{
		if ( depth > 12 || !links.TryGetValue( (n, field), out var to ) ) return null;
		if ( to.To.In.Face == to.To && to.To.In.Ref is { } outside ) return Link( outside, to.In, depth + 1 ) ?? to.To;   // out of the prefab to what its placement links
		if ( to.To.Child?.Face is { } face && Link( face, to.In, depth + 1 ) is { } inner ) return inner;            // into a prefab
		return to.To;
	}
	/// <summary>Everything a link of a thing ends at (a trigger's several boxes).</summary>
	public IEnumerable<Node> Links( Node n, int field ) => links.Where( l => l.Key.Item1 == n && l.Key.Item2 == field ).Select( l => l.Value.To.In.Face == l.Value.To && l.Value.To.In.Ref is { } r ? Linked( r, l.Value.In ) : [l.Value.To] ).SelectMany( x => x );
	IEnumerable<Node> Linked( Node n, int field ) { var direct = links.Where( l => l.Key.Item1 == n && l.Key.Item2 == field ).Select( l => l.Value.To ).ToList(); return direct; }

	/// <summary>A value a thing is given or has: along its property connection, else its own field of that id.</summary>
	public object Get( Node n, int field, int depth = 0 )
	{
		if ( depth > 24 ) return null;
		if ( values.TryGetValue( (n, field), out var from ) ) return Output( from.From, from.Out, depth + 1 );
		return Own( n, field );
	}

	object Output( Node s, int field, int depth )
	{
		if ( depth > 24 ) return null;
		if ( s.Child?.Face is { } face ) return values.TryGetValue( (face, field), out var inner ) ? Output( inner.From, inner.Out, depth + 1 ) : Own( face, field );   // what the prefab gives out
		if ( s.In.Face == s ) return s.In.Ref is { } r && values.TryGetValue( (r, field), out var outer ) ? Output( outer.From, outer.Out, depth + 1 ) : Own( s, field );   // what it is given from outside
		if ( fs.Profile.LogicOutput is { } own && own( this, s, field, out var ownValue ) ) return ownValue;   // the game's own kinds (GameProfile)
		if ( OutputMore( s, field, depth, out var more ) ) return more;
		switch ( s.Type )
		{
			case "BoolEntityData" or "SyncedBoolEntityData": return state.TryGetValue( s, out var b ) ? b.On : Get( s, s.Type == "SyncedBoolEntityData" ? In : Value, depth + 1 ) as bool? ?? s.Data.Get<bool>( "DefaultValue" );
			case "SyncedIntEntityData" or "SyncedFloatEntityData": return Get( s, In, depth + 1 ) ?? 0;   // passes on what it is given
			case "MathEntityData": return Sum( s, depth );
			case "RandomFloatEntityData": return randoms.TryGetValue( s, out var drawn ) ? drawn : s.Data.Get<float>( "Min" );
			case "TimeOfDayQueryEntityData": return TimeOfDay();
			case "TimeOfDayBlendEntityData": return Blend( s, field, Convert.ToSingle( values.ContainsKey( (s, Id( "Time" )) ) ? Get( s, Id( "Time" ), depth + 1 ) ?? 0f : TimeOfDay() ) );
			case "NotEntityData": return !(Get( s, In, depth + 1 ) as bool? ?? false);
			case "AndEntityData": return values.Where( v => v.Key.Item1 == s ).All( v => Output( v.Value.From, v.Value.Out, depth + 1 ) as bool? ?? false );
			case "CharacterSpawnReferenceObjectData" or "BlueprintSpawnReferenceObjectData": return spawned.Contains( s );
		}
		return Own( s, field );
	}

	/// <summary>A field of its own by the id of its name, or an interface field's value.</summary>
	object Own( Node n, int field )
	{
		if ( n.Type == "InterfaceDescriptorData" && n.In.Ref is null && n.In.Parent is null && Given?.Invoke( field ) is { } given ) return given;   // the top prefab: its host
		if ( n.Type == "InterfaceDescriptorData" ) return Typed( n.Data.List( "Fields" ).OfType<EbxObject>().FirstOrDefault( f => Convert.ToInt32( f["Id"] ?? 0 ) == field )?["Value"] );
		foreach ( var (k, v) in n.Data.Fields ) if ( Id( k ) == field ) return v;
		return null;
	}

	/// <summary>
	/// An interface field's value as the data writes it, a type and a value ("Boolean True", "Int32 4", "Float32 100"): as that value.
	/// Read as a plain string it is never true, and a lair runner's activity switch never turned on (found 2026-12-18).
	/// </summary>
	static object Typed( object value )
	{
		if ( value is not string s ) return value; int cut = s.IndexOf( ' ' ); if ( cut <= 0 ) return value;
		string type = s[..cut], v = s[(cut + 1)..].Trim(); var c = System.Globalization.CultureInfo.InvariantCulture;
		return type switch
		{
			"Boolean" => v.Equals( "True", StringComparison.OrdinalIgnoreCase ),
			"Int8" or "Int16" or "Int32" or "Int64" or "UInt8" or "UInt16" => int.TryParse( v, System.Globalization.NumberStyles.Integer, c, out int i ) ? i : value,
			"UInt32" or "UInt64" => ulong.TryParse( v, System.Globalization.NumberStyles.Integer, c, out ulong u ) ? unchecked( (int)u ) : value,
			"Float32" or "Float64" => float.TryParse( v, System.Globalization.NumberStyles.Float, c, out float x ) ? x : value,
			_ => value,
		};
	}

	/// <summary>
	/// A MathEntity's program over what it is given. Its registers are typed (from the data, 2026-12-20: #102 of faith_movement_audio writes
	/// bool r0 by EqI, then float r0 by ConstF, and iff takes (bool r0, float r0, float r1)): bools, whole numbers, floats, vectors and
	/// transforms each have their own. A function is named by the hash of its name and takes the registers its FunctionCall lists; Return
	/// says which kind it gives back (1 bool, 2 int, 4 float, 16 vector, 64 transform).
	/// </summary>
	object Sum( Node m, int depth )
	{
		var asm = m.Data["Assembly"] as EbxObject; var code = asm?.List( "Instructions" ).OfType<EbxObject>() ?? [];
		var calls = asm?.List( "FunctionCalls" ).OfType<EbxObject>().Select( c => c.List( "Parameters" ).Select( Convert.ToInt32 ).ToArray() ).ToList() ?? [];
		var B = new bool[16]; var I = new int[16]; var F = new float[16]; var V = new Vector3[16]; var T = new Matrix4x4[16];
		static int Int( object v ) => v switch { int i => i, bool b => b ? 1 : 0, float f => (int)f, IConvertible c => Convert.ToInt32( c ), _ => 0 };
		static bool Bool( object v ) => v switch { bool b => b, int i => i != 0, float f => f != 0, _ => false };
		static float Float( object v ) => v switch { float f => f, double d => (float)d, int i => i, bool b => b ? 1 : 0, IConvertible c => Convert.ToSingle( c ), _ => 0 };
		static bool In( int r ) => r >= 0 && r < 16;
		foreach ( var i in code )
		{
			string op = (i["Code"] is EbxEnum e ? e.Name : i["Code"]?.ToString())?.Replace( "MathOpCode_", "" ) ?? ""; int res = Convert.ToInt32( i["Result"] ), a = Convert.ToInt32( i["Param1"] ), b = Convert.ToInt32( i["Param2"] );
			if ( op == "Return" ) return a switch { 1 => B[In( res ) ? res : 0], 2 => I[In( res ) ? res : 0], 4 => F[In( res ) ? res : 0], 16 => V[In( res ) ? res : 0], 64 => T[In( res ) ? res : 0], _ => B[In( res ) ? res : 0] };
			if ( !In( res ) ) continue;
			switch ( op )
			{
				case "InputB": B[res] = Bool( Get( m, a, depth + 1 ) ); break;
				case "InputI": I[res] = Int( Get( m, a, depth + 1 ) ); break;
				case "InputF": F[res] = Float( Get( m, a, depth + 1 ) ); break;
				case "InputV3": V[res] = Get( m, a, depth + 1 ) switch { Vector3 v => v, Matrix4x4 t => t.Translation, _ => default }; break;
				case "InputT": T[res] = Get( m, a, depth + 1 ) is Matrix4x4 t2 ? t2 : Matrix4x4.Identity; break;
				case "ConstB": B[res] = a != 0; break;
				case "ConstI": I[res] = a; break;
				case "ConstF": F[res] = BitConverter.Int32BitsToSingle( a ); break;
				case "NotB" when In( a ): B[res] = !B[a]; break;
				case "AndB" when In( a ) && In( b ): B[res] = B[a] && B[b]; break;
				case "OrB" when In( a ) && In( b ): B[res] = B[a] || B[b]; break;
				case "AddI" when In( a ) && In( b ): I[res] = I[a] + I[b]; break;
				case "SubI" when In( a ) && In( b ): I[res] = I[a] - I[b]; break;
				case "MulI" when In( a ) && In( b ): I[res] = I[a] * I[b]; break;
				case "EqI" when In( a ) && In( b ): B[res] = I[a] == I[b]; break;
				case "NotEqI" when In( a ) && In( b ): B[res] = I[a] != I[b]; break;
				case "GreaterI" when In( a ) && In( b ): B[res] = I[a] > I[b]; break;
				case "GreaterEqI" when In( a ) && In( b ): B[res] = I[a] >= I[b]; break;
				case "LessI" when In( a ) && In( b ): B[res] = I[a] < I[b]; break;
				case "LessEqI" when In( a ) && In( b ): B[res] = I[a] <= I[b]; break;
				case "AddF" when In( a ) && In( b ): F[res] = F[a] + F[b]; break;
				case "SubF" when In( a ) && In( b ): F[res] = F[a] - F[b]; break;
				case "MulF" when In( a ) && In( b ): F[res] = F[a] * F[b]; break;
				case "DivF" when In( a ) && In( b ): F[res] = F[b] != 0 ? F[a] / F[b] : 0; break;
				case "NegF" when In( a ): F[res] = -F[a]; break;
				case "EqF" when In( a ) && In( b ): B[res] = F[a] == F[b]; break;
				case "NotEqF" when In( a ) && In( b ): B[res] = F[a] != F[b]; break;
				case "GreaterF" when In( a ) && In( b ): B[res] = F[a] > F[b]; break;
				case "GreaterEqF" when In( a ) && In( b ): B[res] = F[a] >= F[b]; break;
				case "LessF" when In( a ) && In( b ): B[res] = F[a] < F[b]; break;
				case "LessEqF" when In( a ) && In( b ): B[res] = F[a] <= F[b]; break;
				case "Func" when calls.ElementAtOrDefault( b ) is { } on && on.All( In ):
					int P( int k ) => k < on.Length ? on[k] : 0;
					if ( a == FnIff ) F[res] = B[P( 0 )] ? F[P( 1 )] : F[P( 2 )];
					else if ( a == FnIfb ) B[res] = B[P( 0 )] ? B[P( 1 )] : B[P( 2 )];
					else if ( a == FnIfi ) I[res] = B[P( 0 )] ? I[P( 1 )] : I[P( 2 )];
					else if ( a == FnClampf ) F[res] = Math.Clamp( F[P( 0 )], F[P( 1 )], MathF.Max( F[P( 1 )], F[P( 2 )] ) );
					else if ( a == FnClampi ) I[res] = Math.Clamp( I[P( 0 )], I[P( 1 )], Math.Max( I[P( 1 )], I[P( 2 )] ) );
					else if ( a == FnAbsf ) F[res] = MathF.Abs( F[P( 0 )] );
					else if ( a == FnMinf ) F[res] = MathF.Min( F[P( 0 )], F[P( 1 )] );
					else if ( a == FnMini ) I[res] = Math.Min( I[P( 0 )], I[P( 1 )] );
					else if ( a == FnMaxf ) F[res] = MathF.Max( F[P( 0 )], F[P( 1 )] );
					else if ( a == FnFloatb ) F[res] = B[P( 0 )] ? 1 : 0;
					else if ( a == FnFloati ) F[res] = I[P( 0 )];
					else if ( a == FnIntf ) I[res] = (int)F[P( 0 )];
					else if ( a == FnAtan2 ) F[res] = MathF.Atan2( F[P( 0 )], F[P( 1 )] );
					else if ( a == FnDistancev3 ) F[res] = Vector3.Distance( V[P( 0 )], V[P( 1 )] );
					else if ( a == FnNormv3 ) V[res] = V[P( 0 )].LengthSquared() > 1e-12f ? Vector3.Normalize( V[P( 0 )] ) : default;
					// any other function stays quiet: the one read as a clamp before is clampi (named above); ift, ifv2 and ifv4 (the game's
					// if-then-else over a transform, a vec2, a vec4) have no registers here
					break;
			}
		}
		return null;
	}
	static readonly int FnIff = Id( "iff" ), FnIfb = Id( "ifb" ), FnIfi = Id( "ifi" ), FnClampf = Id( "clampf" ), FnClampi = Id( "clampi" ), FnAbsf = Id( "absf" ), FnMinf = Id( "minf" ),
		FnMini = Id( "mini" ), FnMaxf = Id( "maxf" ), FnFloatb = Id( "floatb" ), FnFloati = Id( "floati" ), FnIntf = Id( "intf" ), FnAtan2 = Id( "atan2" ), FnDistancev3 = Id( "distancev3" ), FnNormv3 = Id( "normv3" );

	/// <summary>The time of day, in seconds from midnight: the city's clock (noon until somebody says).</summary>
	public Func<float> TimeOfDay = () => 43200;

	/// <summary>How much one of a TimeOfDayBlend's intervals (asked for by its name) holds at a time of day: the latest to have begun holds
	/// fully, faded in from the one before over its BlendTime.</summary>
	static float Blend( Node s, int field, float time )
	{
		var all = s.Data.List( "TimeOfDayIntervals" ).Select( i => s.In.Part.Resolve( i ) ).Where( i => i is not null ).OrderBy( i => i.Get<float>( "ActivateTime" ) ).ToList(); if ( all.Count == 0 ) return 0;
		const float Day = 86400; time = (time % Day + Day) % Day;
		int now = all.FindLastIndex( i => i.Get<float>( "ActivateTime" ) <= time ); if ( now < 0 ) now = all.Count - 1;
		int before = (now - 1 + all.Count) % all.Count; float since = (time - all[now].Get<float>( "ActivateTime" ) + Day) % Day, blend = all[now].Get<float>( "BlendTime" );
		float share = blend > 0 ? Math.Clamp( since / blend, 0, 1 ) : 1;
		float weight = 0; if ( Id( all[now].Get<string>( "Name" ) ?? "" ) == field ) weight += share; if ( before != now && Id( all[before].Get<string>( "Name" ) ?? "" ) == field ) weight += 1 - share;
		return weight;
	}

	// ---- running

	sealed class State { public bool On, Inside, Off; public HashSet<int> Got; }
	readonly Dictionary<Node, State> state = new(); readonly HashSet<Node> spawned = new();
	readonly List<(double At, Node Node, int Event)> pending = new(); double clock;
	/// <summary>The timelines that play, and how far they are.</summary>
	public readonly Dictionary<Node, float> Playing = new();
	/// <summary>A character spawner has spawned; a customization was applied to whom a node links; what happened (for a log).</summary>
	public Action<Node> Spawned; public Action<Node> Customized; public Action<string> Heard;
	/// <summary>A sound entity got an event (its patch's Start, Stop or one of its own): for whoever plays it.</summary>
	public Action<Node, int> Sounded;
	/// <summary>
	/// A voice-over event entity was triggered and its TriggerDelay has passed: its VoEvent (an event of a voice-over logic asset) is to be
	/// raised, by the character it links to (<see cref="Speaker"/>).
	/// </summary>
	public Action<Node> Voiced;
	static readonly int Character = Id( "Character" ), SayNow = Id( "(ours) SayNow" );
	/// <summary>Whom a voice-over event entity speaks for: its Character link, followed out of its prefabs.</summary>
	public Node Speaker( Node vo ) => Link( vo, Character );
	/// <summary>Where a character stands now (its proxy or spawner), if the one who runs the graph knows: look triggers measure from it.</summary>
	public Func<Node, Vector3?> Whereabouts;

	State Of( Node n ) { if ( !state.TryGetValue( n, out var s ) ) state[n] = s = new State { On = n.Type is "EventGateEntityData" or "PropertyGateEntityData" ? n.Data.Get<bool>( "Default" ) : n.Type == "BoolEntityData" && n.Data.Get<bool>( "DefaultValue" ), Inside = n.Type == "CharacterLookAtTriggerEntityData" && !n.Data.Get<bool>( "StartTriggerLookingAt", true ), Off = KindOf( n ) is "AreaTriggerEntityData" or "CharacterLookAtTriggerEntityData" && !n.Data.Get<bool>( "Enabled", true ) || n.Type == "TimeOfDayQueryEntityData" && !n.Data.Get<bool>( "EnabledOnLoad", true ) }; return s; }

	/// <summary>Everything that starts by itself.</summary>
	public void Start()
	{
		compares = Nodes.Where( n => n.Type is "CompareBoolEntityData" or "CompareIntEntityData" or "CompareFloatEntityData" && n.Data.Get<bool>( "TriggerOnPropertyChange" ) ).ToList(); triggers = Nodes.Where( n => KindOf( n ) == "AreaTriggerEntityData" ).ToList();
		clocks = Nodes.Where( n => n.Type == "TimeOfDayQueryEntityData" ).ToList(); lookers = Nodes.Where( n => n.Type == "CharacterLookAtTriggerEntityData" ).ToList();
		foreach ( var n in Nodes.ToList() )
			switch ( KindOf( n ) )
			{
				case "DelayEntityData" when n.Data.Get<bool>( "AutoStart" ): After( n.Data.Get<float>( "Delay" ), n, Out ); break;
				case "TimelineEntityData" when n.Data.Get<bool>( "AutoPlay" ): Receive( n, Play ); break;
				case "CharacterSpawnReferenceObjectData" or "BlueprintSpawnReferenceObjectData" when n.Data.Get<bool>( "InitialAutoSpawn" ) && n.Data.Get<bool>( "Enabled", true ): Receive( n, Spawn ); break;
				case "CompareBoolEntityData" when n.Data.Get<bool>( "TriggerOnStart" ): Compare( n ); break;
				case "CompareIntEntityData" or "CompareFloatEntityData" when n.Data.Get<bool>( "TriggerOnStart" ): Weigh( n ); break;
				case "WriteAntGameStateEntityData" when n.Data.Get<bool>( "WriteOnceOnSpawn" ) || n.Data.Get<bool>( "StartWritingContinouslyOnSpawn" ): if ( n.Data.Get<bool>( "StartWritingContinouslyOnSpawn" ) ) writing.Add( n ); Write( n ); break;
			}
	}

	void After( float seconds, Node n, int ev ) => pending.Add( (clock + MathF.Max( seconds, 0 ), n, ev) );

	/// <summary>A thing sends an event: to all it is connected to.</summary>
	public void Fire( Node n, int ev )
	{
		if ( !events.TryGetValue( (n, ev), out var to ) ) return;
		foreach ( var (t, i) in to.ToList() ) Receive( t, i );
	}

	/// <summary>Every event as it arrives somewhere, for whoever wants to follow the logic (a test).</summary>
	public Action<Node, int> Traced;
	/// <summary>A thing gets an event: into a prefab, out of one, or to itself.</summary>
	public void Receive( Node t, int ev )
	{
		Traced?.Invoke( t, ev );
		if ( t.Child?.Face is { } face ) { Fire( face, ev ); return; }
		if ( t.In.Face == t ) { if ( t.In.Ref is { } r ) Fire( r, ev ); return; }
		var s = Of( t );
		switch ( KindOf( t ) )
		{
			case "DelayEntityData": if ( ev == Reset || ev == Stop ) pending.RemoveAll( p => p.Node == t ); else { if ( t.Data.Get<bool>( "RemoveDuplicateEvents" ) ) pending.RemoveAll( p => p.Node == t ); After( t.Data.Get<float>( "Delay" ), t, Out ); } break;
			case "RandomDelayEntityData": { float lo = t.Data.Get<float>( "MinDelay" ), hi = MathF.Max( lo, t.Data.Get<float>( "MaxDelay" ) ); After( lo + random.NextSingle() * (hi - lo), t, Out ); break; }
			case "EventSyncEntityData": case "EventSplitterEntityData": foreach ( var o in outs.GetValueOrDefault( t )?.ToList() ?? [] ) Fire( t, o ); break;
			case "EventGateEntityData": if ( ev == Open ) s.On = true; else if ( ev == Close ) s.On = false; else if ( s.On ) Fire( t, Out ); break;
			case "RandomMultiEventEntityData": { var choice = outs.GetValueOrDefault( t ); if ( choice is { Count: > 0 } ) Fire( t, choice[random.Next( choice.Count )] ); break; }
			case "BoolEntityData": if ( ev == SetTrue ) s.On = true; else if ( ev == SetFalse ) s.On = false; else if ( ev == Toggle ) s.On = !s.On; break;
			case "CompareBoolEntityData": Compare( t ); break;
			case "CompareIntEntityData" or "CompareFloatEntityData": Weigh( t ); break;
			case "EventAndGateEntityData":
				// the game's: In1..In<EventCount> (at most 16) each count once; at the last it sends Out once and stays done until Reset
				if ( ev == Reset ) { s.Got?.Clear(); s.Off = false; break; }
				{
					int count = Math.Clamp( Convert.ToInt32( t.Data["EventCount"] ?? 1 ), 1, 16 ); int at = Array.IndexOf( AndInputs, ev ); if ( s.Off || at < 0 || at >= count ) break;
					(s.Got ??= new()).Add( ev ); if ( s.Got.Count >= count ) { s.Off = true; Fire( t, Out ); }
				}
				break;
			case "TimeOfDayQueryEntityData": if ( ev == Enable ) s.Off = false; else if ( ev == Disable ) s.Off = true; break;
			case "SelectEventEntityData":   // the event named by the Selected'th of its names (Plastic's habitat: "Default" before the story)
				{ var names = t.Data.List( "Events" ).Select( e => e?.ToString() ).ToList(); int i = Convert.ToInt32( Get( t, Id( "Selected" ) ) ?? 0 ); if ( i >= 0 && i < names.Count && names[i] is { Length: > 0 } name ) Fire( t, Id( name ) ); break; }
			case "WriteAntGameStateEntityData":
				if ( ev == WriteOnce ) Write( t ); else if ( ev == StartWriting ) { writing.Add( t ); Write( t ); } else if ( ev == StopWriting ) writing.Remove( t );
				break;
			case "RandomFloatEntityData": { float lo = t.Data.Get<float>( "Min" ), hi = t.Data.Get<float>( "Max" ); randoms[t] = lo + random.NextSingle() * MathF.Max( 0, hi - lo ); break; }
			case "VoiceOverConversationEntityData": if ( ev == Trigger && Conversation( t ) is { Count: > 0 } said ) { Heard?.Invoke( $"say {said[0].Wave}" ); Says?.Invoke( said ); Spoke?.Invoke( t, said ); } break;
			case "CharacterLookAtTriggerEntityData":
				if ( ev == Enable && s.Off ) { s.Off = false; Fire( t, OnEnabled ); } else if ( ev == Disable && !s.Off ) { s.Off = true; Fire( t, OnDisabled ); }
				break;
			case "SoundEntityData": Sounded?.Invoke( t, ev ); break;
			case "VoiceOverEventEntityData": if ( ev == Trigger ) After( t.Data.Get<float>( "TriggerDelay" ), t, SayNow ); break;
			case "PrintDebugTextEntityData": Heard?.Invoke( $"\"{t.Data.Get<string>( "Text" )}\"" ); break;
			case "TimelineEntityData":
				if ( ev == Play ) { bool fresh = !Playing.ContainsKey( t ) || t.Data.Get<bool>( "ResetTimeOnStarted" ); if ( fresh ) Playing[t] = 0; Started[t] = clock; Fire( t, OnStarted ); Heard?.Invoke( $"play {t}" ); if ( fresh ) Happen( t, 0, 0, true ); }
				else if ( ev == Stop ) { if ( Playing.Remove( t ) ) { Fire( t, OnStopped ); Heard?.Invoke( $"stop {t}" ); } }
				else if ( ev == Pause ) Playing.Remove( t );
				break;
			case "AreaTriggerEntityData": Heard?.Invoke( $"{(ev == Enable ? "enable" : ev == Disable ? "disable" : ev.ToString())} {t}" ); if ( ev == Enable ) s.Off = false; else if ( ev == Disable ) { if ( s.Inside ) { s.Inside = false; Fire( t, OnLeave ); } s.Off = true; } break;
			case "CharacterSpawnReferenceObjectData" or "BlueprintSpawnReferenceObjectData": if ( ev == Spawn && spawned.Add( t ) ) { Spawned?.Invoke( t ); Heard?.Invoke( $"spawn {t} {Named( t.Data["Template"] )}" ); Fire( t, OnSpawned ); } break;
			case "CustomizeCharacterEntityData": if ( ev == Apply ) { Customized?.Invoke( t ); Heard?.Invoke( $"apply {Named( t.Data["CustomizeCharacterData"] )}" ); } break;
			default: ReceiveMore( t, ev, s ); break;
		}
	}

	void Compare( Node c ) { bool v = Get( c, Bool ) as bool? ?? false; Of( c ).On = v; Fire( c, v ? OnTrue : OnFalse ); }

	/// <summary>A comparison of two numbers: every one of its outputs that holds.</summary>
	void Weigh( Node c ) { var (a, b) = Pair( c ); bool[] holds = [a == b, a != b, a < b, a > b, a <= b, a >= b]; for ( int i = 0; i < holds.Length; i++ ) if ( holds[i] ) Fire( c, Outcomes[i] ); }
	(double A, double B) Pair( Node c ) { static double D( object v ) => v switch { bool b => b ? 1 : 0, IConvertible x => Convert.ToDouble( x ), _ => 0 }; return (D( Get( c, Id( "A" ) ) ), D( Get( c, Id( "B" ) ) )); }
	readonly Dictionary<Node, (double, double)> lastPair = new(); List<Node> clocks, lookers;

	/// <summary>Time goes on: what is due, the timelines' tracks, the triggers round whoever stands where.</summary>
	/// <param name="eye">where the player looks from, and <paramref name="view"/> which way: for the triggers that know when they are looked at</param>
	public void Tick( float dt, Vector3? player, Vector3? eye = null, Vector3? view = null )
	{
		clock += dt;
		for ( int guard = 0; guard < 64; guard++ )
		{
			int due = pending.FindIndex( p => p.At <= clock ); if ( due < 0 ) break;
			var (_, n, ev) = pending[due]; pending.RemoveAt( due ); if ( ev == SayNow ) { Heard?.Invoke( $"voice {n}" ); Voiced?.Invoke( n ); } else Fire( n, ev );
		}
		foreach ( var (t, was) in Playing.ToList() )
		{
			if ( !Playing.ContainsKey( t ) ) continue;
			float end = t.Data.Get<float>( "EndTime" ), now = was + dt * t.Data.Get<float>( "PlaybackRate", 1 ); Playing[t] = now;
			// the events on its tracks, as their moments pass
			Happen( t, was, end > 0 ? MathF.Min( now, end ) : now, false );
			if ( end > 0 && now >= end )
			{
				if ( t.Data.Get<bool>( "Looping" ) ) { Playing[t] = now - end; Fire( t, OnLooped ); Happen( t, 0, now - end, true ); }
				else { Playing.Remove( t ); Heard?.Invoke( $"finish {t}" ); Fire( t, OnFinished ); }   // its end: OnFinished (OnStopped is for a Stop; Kuma's cower goes on to its loop by it)
			}
		}
		// the comparisons that look out for a change
		foreach ( var c in compares ?? [] )
		{
			if ( c.Type != "CompareBoolEntityData" ) { var pair = Pair( c ); bool seen = lastPair.TryGetValue( c, out var was ); lastPair[c] = pair; if ( seen && was != pair ) Weigh( c ); continue; }
			// the first look only takes the value; every change after it fires (2026-12-21: Of() had already made the state, so a value that started
			// false skipped the first look, and its first change - Faith's slide start, CompareBool #59 - was taken for it and never fired)
			bool v = Get( c, Bool ) as bool? ?? false; bool first = seenCompare.Add( c ); var s = Of( c ); if ( !first && s.On == v ) continue; s.On = v; if ( !first ) Fire( c, v ? OnTrue : OnFalse );
		}
		// what is written all the time (a look-at target that may move)
		foreach ( var w in writing.ToList() ) Write( w );
		// the clocks that are asked: they tell the time
		foreach ( var q in clocks ?? [] ) if ( !Of( q ).Off ) foreach ( var o in outs.GetValueOrDefault( q )?.ToList() ?? [] ) Fire( q, o );
		// looked at, the game's way: a change of the look sends OnTrigger (now looking) or OnLookAwayTrigger (no longer); with no Delay at once,
		// and RunOnce first switches it off (OnDisabled), so the second never comes; with a Delay the event waits that long (no data has one)
		if ( eye is { } from && view is { } ahead )
			foreach ( var l in lookers ?? [] )
			{
				var s = Of( l ); if ( s.Off ) continue; bool sees = LooksAt( l, from, ahead ); if ( sees == s.Inside ) continue;
				s.Inside = sees; Heard?.Invoke( $"{(sees ? "looked at" : "looked away from")} {l}" ); int what = sees ? OnTrigger : OnLookAwayTrigger; float delay = l.Data.Get<float>( "Delay" );
				if ( delay > 0 ) { After( delay, l, what ); continue; }
				if ( l.Data.Get<bool>( "RunOnce" ) ) { s.Off = true; Fire( l, OnDisabled ); }
				Fire( l, what );
			}
		if ( player is { } here )
			foreach ( var tr in triggers ?? [] )
			{
				var s = Of( tr ); if ( s.Off ) continue; bool inside = Inside( tr, here );
				if ( inside && !s.Inside ) { s.Inside = true; Heard?.Invoke( $"enter {tr}" ); Fire( tr, OnEnter ); } else if ( !inside && s.Inside ) { s.Inside = false; Fire( tr, OnLeave ); }
			}
	}
	readonly HashSet<Node> seenCompare = new();

	/// <summary>
	/// A timeline's events: the pin it fires along its event connections, the moment, and, for a track that belongs to an entity track,
	/// the entity that track is for and the event it gets straight (an awareness target is enabled so).
	/// </summary>
	readonly Dictionary<Node, (int Pin, float At, Node To, int ToPin)[]> moments = new();
	const int EntityLink = 1697507582;
	(int Pin, float At, Node To, int ToPin)[] Moments( Node timeline )
	{
		if ( moments.TryGetValue( timeline, out var known ) ) return known; var p = timeline.In.Part; var list = new List<(int, float, Node, int)>();
		void Walk( EbxObject o, Node entity, int depth )
		{
			if ( o is null || depth > 8 ) return;
			if ( o.Type == "EntityTrackData" && timeline.In.Nodes.TryGetValue( o, out var track ) ) entity = Link( track, EntityLink );
			if ( o.Type == "EventTrackData" ) foreach ( var k in o.List( "Keyframes" ).OfType<EbxObject>() ) list.Add( (Convert.ToInt32( o["SourcePinId"] ?? 0 ), k.Get<float>( "Time" ), entity, Convert.ToInt32( o["TargetPinId"] ?? 0 )) );
			foreach ( var c in o.List( "Children" ) ) Walk( p.Resolve( c ), entity, depth + 1 );
		}
		Walk( p.Resolve( timeline.Data["TimelineData"] ), null, 0 ); return moments[timeline] = list.ToArray();
	}

	/// <summary>The events of a timeline from one time to another; from the start, those at the start too.</summary>
	void Happen( Node t, float from, float to, bool fromStart )
	{
		foreach ( var (pin, at, entity, toPin) in Moments( t ) )
		{
			if ( !(at > from || fromStart && at >= from) || at > to ) continue;
			Fire( t, pin );
			if ( entity is not null && toPin != 0 ) Receive( entity, toPin );
		}
	}

	/// <summary>The characters a spawner's character is in the prefabs: every proxy whose link ends at it.</summary>
	public IEnumerable<Node> Proxies( Node spawner ) => Nodes.Where( n => Is( n, "CharacterProxyData" ) && links.Keys.Where( k => k.Item1 == n ).Any( k => Link( n, k.Item2 ) == spawner ) );

	/// <summary>The thing a value of this one comes from, through the interfaces: a habitat's locator is the world's.</summary>
	public Node Origin( Node n, int depth = 0 )
	{
		if ( depth > 16 ) return n; var into = values.Keys.Where( k => k.Item1 == n ).Select( k => values[k] ).FirstOrDefault(); if ( into.From is null ) return n;
		var s = into.From;
		if ( s.In.Face == s && s.In.Ref is { } r ) { var outer = values.Keys.Where( k => k.Item1 == r && k.Item2 == into.Out ).Select( k => values[k] ).FirstOrDefault(); return outer.From is null ? n : outer.From.Type == "LocatorEntityData" ? outer.From : Origin( outer.From, depth + 1 ); }
		return s.Type == "LocatorEntityData" ? s : Origin( s, depth + 1 );
	}

	/// <summary>Where a thing stands in the world: its own transform on its instance.</summary>
	public Matrix4x4 Where( Node n ) => Where( n, 0 );
	Matrix4x4 Where( Node n, int depth ) => (n.Data["Transform"] is EbxObject t ? Transforms.LinearTransform( t ) : n.Data["BlueprintTransform"] is EbxObject b ? Transforms.LinearTransform( b ) : Matrix4x4.Identity) * Frame( n.In, depth );

	static readonly int Placed = Id( "BlueprintTransform" );
	/// <summary>
	/// Where an instance stands: as placed, unless something gives its placement a transform (a lair runner's prefab puts the awareness
	/// target it holds onto the lair's look-at locator), then where that is.
	/// </summary>
	Matrix4x4 Frame( Instance i, int depth )
	{
		if ( i.Ref is not { } r || depth > 12 ) return i.Transform;
		if ( values.TryGetValue( (r, Placed), out var from ) && Through( from.From, from.Out ) is { } loc ) return Where( loc, depth + 1 );
		return (r.Data["BlueprintTransform"] is EbxObject b ? Transforms.LinearTransform( b ) : Matrix4x4.Identity) * Frame( r.In, depth + 1 );
	}

	/// <summary>The locator a value comes from, out through the interfaces it passes.</summary>
	Node Through( Node s, int field )
	{
		for ( int k = 0; s is not null && k < 16; k++ )
		{
			if ( s.Type == "LocatorEntityData" ) return s;
			if ( s.In.Face == s && s.In.Ref is { } r && values.TryGetValue( (r, field), out var outer ) ) { (s, field) = (outer.From, outer.Out); continue; }
			return null;
		}
		return null;
	}


	// ---- what characters say, and whether the player looks at them

	readonly Dictionary<Node, float> randoms = new();

	/// <summary>One line of a conversation: who says it (the proxy or spawner its track's source links to), the dialog wave, the patch it
	/// goes through, the face clip that goes with it (AntRef) and how long that runs before the voice starts.</summary>
	public sealed record Line( Node Speaker, string Wave, string Patch, Guid Face, float Lead, int Order );
	/// <summary>A VoiceOverConversation is triggered: its lines, in order.</summary>
	public Action<List<Line>> Says;
	static readonly int Trigger = Id( "Trigger" ), OnTrigger = Id( "OnTrigger" ), OnLookAwayTrigger = Id( "OnLookAwayTrigger" ), OnEnabled = Id( "OnEnabled" ), OnDisabled = Id( "OnDisabled" );
	static readonly int[] AndInputs = Enumerable.Range( 1, 16 ).Select( i => Id( "In" + i ) ).ToArray();

	/// <summary>
	/// The lines of a conversation: of every track the take the take control picks (the value given to the conversation under the
	/// track's TakeControlId, a random float in the greetings, read as a whole number), said by whom the track's SourceId links to.
	/// </summary>
	List<Line> Conversation( Node t )
	{
		var p = t.In.Part; var lines = new List<Line>(); var talk = t.Data["Conversation"] as EbxObject; if ( talk is null ) return lines;
		var infos = t.Data.List( "TrackInfos" ).OfType<EbxObject>().ToList(); var tracks = talk.List( "Tracks" ).Select( p.Resolve ).ToList();
		for ( int i = 0; i < tracks.Count; i++ )
		{
			if ( tracks[i] is not { } track ) continue; var info = infos.ElementAtOrDefault( i );
			int control = Convert.ToInt32( Get( t, unchecked( (int)Convert.ToUInt32( info?["TakeControlId"] ?? 0u ) ) ) is IConvertible c ? Convert.ToSingle( c ) : 0f );
			int take = track.List( "TakeIndexMapping" ).OfType<EbxObject>().FirstOrDefault( m => control >= Convert.ToInt32( m["TakeControlMin"] ?? 0 ) && control <= Convert.ToInt32( m["TakeControlMax"] ?? 0 ) )?.Get<int>( "TakeIndex" ) ?? 0;
			var speaker = info is null ? null : Link( t, unchecked( (int)Convert.ToUInt32( info["SourceId"] ?? 0u ) ) );
			foreach ( var clip in track.List( "Clips" ).Select( p.Resolve ).Where( x => x is not null ) )
			{
				var takes = clip.List( "Takes" ).OfType<EbxObject>().ToList(); if ( takes.Count == 0 ) continue; var chosen = takes[Math.Clamp( take, 0, takes.Count - 1 )];
				var meta = p.Resolve( chosen["Meta"] ); var face = (meta?["FacialAnimation"] as EbxObject)?["AssetGuid"] is Guid g ? g : Guid.Empty;
				if ( Named( chosen["Wave"] ) is { } wave ) lines.Add( new( speaker, wave, Named( track["SamplerNode"] ), face, MathF.Max( 0, -(meta?.Get<float>( "AudioDelay" ) ?? 0) ), Convert.ToInt32( clip["SequenceIndex"] ?? 0 ) ) );
			}
		}
		lines.Sort( ( a, b ) => a.Order.CompareTo( b.Order ) ); return lines;
	}

	/// <summary>Whom a conversation node can have speak: for reading their face clips before they are needed.</summary>
	public IEnumerable<(Node Speaker, Guid Face)> Faces() => Nodes.Where( n => n.Type == "VoiceOverConversationEntityData" ).SelectMany( Every );
	IEnumerable<(Node, Guid)> Every( Node t )
	{
		var p = t.In.Part; var talk = t.Data["Conversation"] as EbxObject; if ( talk is null ) yield break;
		var infos = t.Data.List( "TrackInfos" ).OfType<EbxObject>().ToList(); var tracks = talk.List( "Tracks" ).Select( p.Resolve ).ToList();
		for ( int i = 0; i < tracks.Count; i++ )
		{
			var speaker = infos.ElementAtOrDefault( i ) is { } info ? Link( t, unchecked( (int)Convert.ToUInt32( info["SourceId"] ?? 0u ) ) ) : null; if ( speaker is null || tracks[i] is null ) continue;
			foreach ( var clip in tracks[i].List( "Clips" ).Select( p.Resolve ).Where( x => x is not null ) )
				foreach ( var take in clip.List( "Takes" ).OfType<EbxObject>() )
					if ( (p.Resolve( take["Meta"] )?["FacialAnimation"] as EbxObject)?["AssetGuid"] is Guid g && g != Guid.Empty ) yield return (speaker, g);
		}
	}

	/// <summary>
	/// Whether the player looks at a CharacterLookAtTrigger, as the game tests it (Catalyst's 143973de0): the distance to its target within
	/// MinDistanceToObject .. MaxDistanceToObject, where 0 means no limit; the angle between the view and the target at most FOV degrees
	/// (FOV is the angle from the middle of the view, not the cone's width); with UseEntityDirection also the target facing the eye within FOV;
	/// with CheckOcclusion nothing between the target and the eye (the game allows only the player's own body there; here the host's ray, if
	/// it gives one, decides). The target is the trigger's own transform, or its Transform input when that is connected (a character feeding it:
	/// where that one stands now, its facing not known here).
	/// </summary>
	bool LooksAt( Node t, Vector3 eye, Vector3 view )
	{
		var (at, facing) = LookTarget( t ); var d = at - eye; float far = d.Length(); if ( far < 1e-4f ) return false;
		float min = Num( Get( t, MinDistanceToObject ) ?? t.Data["MinDistanceToObject"] ), max = Num( Get( t, MaxDistanceToObject ) ?? t.Data["MaxDistanceToObject"] );
		if ( (min > 0 && far < min) || (max > 0 && far > max) ) return false;
		float limit = MathF.Cos( Math.Clamp( Num( Get( t, Fov ) ?? t.Data["FOV"] ), 0, 180 ) * MathF.PI / 180 );
		if ( Vector3.Dot( d / far, Vector3.Normalize( view ) ) < limit ) return false;
		if ( t.Data.Get<bool>( "UseEntityDirection" ) && facing is { } f && f.LengthSquared() > 1e-8f && Vector3.Dot( -d / far, Vector3.Normalize( f ) ) < limit ) return false;
		if ( t.Data.Get<bool>( "CheckOcclusion" ) && Cast is { } cast && cast( at, eye ) is not null ) return false;
		return true;
	}
	static readonly int TransformField = Id( "Transform" ), Fov = Id( "FOV" ), MinDistanceToObject = Id( "MinDistanceToObject" ), MaxDistanceToObject = Id( "MaxDistanceToObject" );
	(Vector3 At, Vector3? Facing) LookTarget( Node t )
	{
		if ( values.TryGetValue( (t, TransformField), out var from ) )
		{
			if ( Get( t, TransformField ) is Matrix4x4 or EbxObject ) { var m = Frame( Get( t, TransformField ) ); return (m.Translation, new Vector3( m.M31, m.M32, m.M33 )); }
			if ( from.From is not null && Whereabouts?.Invoke( from.From ) is { } there ) return (there, null);
		}
		return (Where( t ).Translation, null);
	}
	// ---- game states of characters' animation trees

	static readonly int WriteOnce = Id( "WriteOnce" ), StartWriting = Id( "StartWritingContinously" ), StopWriting = Id( "StopWritingContinously" );
	readonly HashSet<Node> writing = new();
	/// <summary>
	/// A game state of a character's animation tree is written (WriteAntGameStateEntity): whom for (the proxy or spawner its link ends at),
	/// which (the Write*GameState object, its AntRef in GameState), and the value: a whole number, a bool, a float, or a world position.
	/// </summary>
	public Action<Node, EbxObject, object> Wrote;

	void Write( Node t )
	{
		if ( Wrote is null ) return;
		var whom = links.Keys.Where( k => k.Item1 == t ).Select( k => Link( t, k.Item2 ) ).Where( x => x is not null ).Distinct().ToList(); if ( whom.Count == 0 ) return;
		foreach ( var o in t.Data.List( "AntGameStates" ).Select( t.In.Part.Resolve ).Where( o => o is not null ) )
		{
			object v = o.Type switch
			{
				"WriteEnumerationGameState" or "WriteIntegerGameState" or "WriteIntGameState" => Convert.ToInt32( o["Value"] ?? 0 ),
				"WriteBoolGameState" => o["Value"] is true,
				"WriteFloatGameState" => Convert.ToSingle( o["Value"] ?? 0f ),
				_ when o.Type.Contains( "Vector3" ) => values.TryGetValue( (t, Convert.ToInt32( o["PropertyHash"] ?? 0 )), out var from ) && Through( from.From, from.Out ) is { } loc ? Where( loc ).Translation
					: (o["Value"] is EbxObject lt ? Transforms.LinearTransform( lt ) * Frame( t.In, 0 ) : Frame( t.In, 0 )).Translation,
				_ => null,
			};
			if ( v is not null ) foreach ( var w in whom ) Wrote( w, o, v );
		}
	}

	/// <summary>Whether a point is in a trigger: its own spheres and boxes, and those its placement links to it.</summary>
	bool Inside( Node trigger, Vector3 at )
	{
		if ( !shapesOf.TryGetValue( trigger, out var shapes ) ) shapesOf[trigger] = shapes = Links( trigger, Shape ).Concat( LinkedShapes( trigger ) ).Distinct().ToList();
		foreach ( var shape in shapes )
		{
			var m = Where( shape ); if ( !Matrix4x4.Invert( m, out var back ) ) continue; var local = Vector3.Transform( at, back );
			if ( shape.Type == "SphereData" ) { var c = shape.Data["Position"] is EbxObject v ? new Vector3( Convert.ToSingle( v["x"] ), Convert.ToSingle( v["y"] ), Convert.ToSingle( v["z"] ) ) : Vector3.Zero; if ( Vector3.Distance( Vector3.Transform( at, back ), c ) <= shape.Data.Get<float>( "Radius" ) ) return true; }
			else if ( shape.Type == "OBBData" && shape.Data["HalfExtents"] is EbxObject h ) { var e = new Vector3( Convert.ToSingle( h["x"] ), Convert.ToSingle( h["y"] ), Convert.ToSingle( h["z"] ) ); if ( MathF.Abs( local.X ) <= e.X && MathF.Abs( local.Y ) <= e.Y && MathF.Abs( local.Z ) <= e.Z ) return true; }
		}
		return false;
	}
	readonly Dictionary<Node, List<Node>> shapesOf = new();

	/// <summary>
	/// For a debug view: every area trigger, whether it is switched on and the player is inside, and its shapes in the world (a box's
	/// half sizes in its own axes, or a sphere's centre in them and its radius).
	/// </summary>
	public IEnumerable<(Node Trigger, bool On, bool Inside, List<(Matrix4x4 At, Vector3? Half, Vector3 Centre, float Radius)> Shapes)> Triggers()
	{
		static Vector3 V( EbxObject v ) => new( Convert.ToSingle( v["x"] ), Convert.ToSingle( v["y"] ), Convert.ToSingle( v["z"] ) );
		foreach ( var t in triggers ?? [] )
		{
			var s = Of( t ); if ( !shapesOf.TryGetValue( t, out var shapes ) ) shapesOf[t] = shapes = Links( t, Shape ).Concat( LinkedShapes( t ) ).Distinct().ToList();
			yield return (t, !s.Off, s.Inside, shapes.Select( sh => (Where( sh ), sh.Data["HalfExtents"] is EbxObject h ? V( h ) : (Vector3?)null, sh.Data["Position"] is EbxObject c ? V( c ) : Vector3.Zero, sh.Data.Get<float>( "Radius" )) ).ToList());
		}
	}
	public IEnumerable<Node> LinkedShapes( Node trigger ) => links.Where( l => l.Key.Item1 == trigger && l.Key.Item2 == Shape && l.Value.To.In.Face == l.Value.To ).SelectMany( l => l.Value.To.In.Ref is { } r ? links.Where( k => k.Key.Item1 == r && k.Key.Item2 == l.Value.In ).Select( k => k.Value.To ) : [] );
}
