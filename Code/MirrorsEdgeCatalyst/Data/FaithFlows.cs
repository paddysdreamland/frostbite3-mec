using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

/// <summary>
/// One of the game's state flows (StateFlowControllerAsset), read as data and stepped by its own rules: its nodes, what each plays, what must
/// hold to enter one, and the ways out of it in their order with their conditions, branch windows and where they enter the next.
/// Traced 2026-12-24 (C:/FrostbitePort/reference/faith_map/splines/SPLINE_MAP.md 10). The runtime's own list (a node's FlattenedTransitions)
/// has a target's entry conditions added to the way's, and the ways of a conduit - or of a flow the target plays - nested under it: a way is
/// taken when its conditions, the target's entry conditions and, for a conduit, one of its children's hold; the first in the list wins.
/// </summary>
public sealed class FaithFlow
{
	/// <summary>A game state that must be on (Want) or off. Two states can share a name: such a one is "Name@id".</summary>
	public readonly record struct Condition( string Name, bool Want );
	public enum Plays { Nothing, Sequence, Table, Space, SignalSpace, Clip, Layers }

	/// <summary>What a node plays: its kind and name, whether it loops, the state its playback rate comes from, a layer set's layers.</summary>
	public sealed class Play
	{
		public Plays Kind; public string Name, Rate, Mask; public bool Loops, Additive; public Play[] Layers = [];
		public IEnumerable<Play> All() => Layers.SelectMany( l => l.All() ).Prepend( this );
	}

	public sealed class Way
	{
		public Node To; public Condition[] If;
		/// <summary>The branch window it leaves in, and the in-window of the next node's sequence it enters at (null: none).</summary>
		public string Window, InWindow;
		/// <summary>BranchInPhase: 3 on the ways between the swing and its slowing down, which cross in the same named window of both; 0 else.</summary>
		public int InPhase, AtEndOffset;
		public bool AtEnd, AfterFirst;
	}

	public sealed class Node
	{
		public string Name; public bool Conduit; public Condition[] Entry; public Play Play = new(); public readonly List<Way> Ways = new();
		internal Guid Id;
		/// <summary>The node by its own id, for a name two nodes share.</summary>
		public string Key => AntPackage.Exact( Name, Id );
	}

	public string Name; public Node Start; public readonly List<Node> Nodes = new();
	public Node Find( string node ) => Nodes.FirstOrDefault( n => n.Name == node );
	public IEnumerable<Play> Played => Nodes.SelectMany( n => n.Play.All() );

	public static FaithFlow Read( AntPackage p, string name )
	{
		var flow = p.Find( "StateFlowControllerAsset", name ); if ( !flow.Valid ) return null;
		var f = new FaithFlow { Name = name }; var made = new Dictionary<Guid, Node>(); var queue = new Queue<Guid>();
		string Named( Guid g ) => g == default ? null : p.Find( g ) is { Valid: true } o ? o.String( "__name" ) : null;
		Condition[] Conditions( AntPackage.Item it, string on, string off )
		{
			string State( Guid g ) => p.Find( g ) is { Valid: true } s && s.String( "__name" ) is { Length: > 0 } n ? (p.Twice( s.TypeName, n ) ? AntPackage.Exact( n, g ) : n) : "?" + g.ToString( "N" )[..8];
			return it.Guids( on ).Select( g => new Condition( State( g ), true ) ).Concat( it.Guids( off ).Select( g => new Condition( State( g ), false ) ) ).ToArray();
		}
		static bool Never( Condition[] c ) => c.Any( x => x is { Name: "Constant.False", Want: true } or { Name: "Constant.True", Want: false } );
		Node Of( Guid id )
		{
			if ( id == default ) return null; if ( made.TryGetValue( id, out var had ) ) return had;
			var it = p.Find( id ); if ( !it.Valid ) return made[id] = null;
			var n = new Node { Id = id, Name = it.String( "__name" ), Conduit = it.Int( "NodeType" ) == 1, Entry = Conditions( it, "EntryConditionsRequiredTrue", "EntryConditionsRequiredFalse" ) };
			n.Play = PlayOf( p, it.Guid( "SubjectController" ) ); made[id] = n; f.Nodes.Add( n ); queue.Enqueue( id ); return n;
		}
		f.Start = Of( flow.Guid( "StartNode" ) );
		while ( queue.Count > 0 )
		{
			var id = queue.Dequeue(); var it = p.Find( id ); var n = made[id];
			var own = it.Guids( "Transitions" ); var links = it.Guids( "TransitionLinks" );
			for ( int i = 0; i < own.Length || i < links.Length; i++ )
			{
				// each place in the list is a transition of the node's own, or a link to one
				var g = i < own.Length && own[i] != default ? own[i] : i < links.Length ? links[i] : default;
				if ( g == default || p.Find( g ) is not { Valid: true } t ) continue;
				var w = new Way
				{
					If = Conditions( t, "ConditionsRequiredTrue", "ConditionsRequiredFalse" ), Window = Named( t.Guid( "BranchWindowTypeAsset" ) ), InWindow = Named( t.Guid( "BranchInWindowTypeAsset" ) ),
					InPhase = t.Int( "BranchInPhase" ), AtEnd = t.Int( "BranchAtEnd" ) != 0, AtEndOffset = t.Int( "BranchAtEndOffset" ), AfterFirst = t.Int( "BranchAfterFirstUpdate" ) != 0,
				};
				if ( Never( w.If ) ) continue;   // switched off in the data (Constant.False)
				w.To = Of( t.Guid( "To" ) ); if ( w.To is not null && !Never( w.To.Entry ) ) n.Ways.Add( w );
			}
		}
		return f.Start is null ? null : f;
	}

	static Play PlayOf( AntPackage p, Guid id )
	{
		var made = new Play();
		for ( int k = 0; k < 8 && p.Find( id ) is { Valid: true } c; k++ )
		{
			made.Name = c.String( "__name" );
			switch ( c.TypeName )
			{
				case "LoopingControllerAsset": made.Loops = true; id = c.Guid( "SubjectControllerAsset" ); continue;
				case "PlaybackRateControllerAsset": made.Rate = p.Find( c.Guid( "TimeScaleGameState" ) ) is { Valid: true } r ? r.String( "__name" ) : null; id = c.Guid( "Subject" ); continue;
				case "ExpressionControllerAsset": id = c.Guid( "SubjectControllerAsset" ); continue;
				case "ContextDatabaseChooserWrapperAsset": made.Kind = Plays.Table; made.Name = p.Find( c.Guid( "ContextDatabaseAsset" ) ) is { Valid: true } t ? t.String( "__name" ) : null; return made;
				case "SequenceContainerAsset": made.Kind = Plays.Sequence; return made;
				case "SyncPointBlendSpaceControllerAsset": made.Kind = Plays.Space; return made;
				case "SignalBlendSpaceControllerAsset": made.Kind = Plays.SignalSpace; return made;
				case "ClipControllerAsset": made.Kind = Plays.Clip; return made;
				case "LayersControllerAsset":
					var parts = c.Guids( "ControllerAssets" ); var masks = c.Guids( "BlendMaskControllers" ); var modes = c.Ints( "BlendModes" ); made.Kind = Plays.Layers; made.Layers = new Play[parts.Length];
					for ( int i = 0; i < parts.Length; i++ )
					{
						made.Layers[i] = PlayOf( p, parts[i] ); made.Layers[i].Additive = i < modes.Length && modes[i] == 1;
						if ( i < masks.Length && p.Find( masks[i] ) is { Valid: true } m ) made.Layers[i].Mask = m.String( "__name" );
					}
					return made;
				default: return made;
			}
		}
		return made;
	}

	static bool Hold( Condition[] c, Func<string, bool> on ) { foreach ( var x in c ) if ( on( x.Name ) != x.Want ) return false; return true; }

	/// <summary>The node entering this one comes to: itself where its entry conditions hold, through a conduit the first child that can be; null if none.</summary>
	public static Node Enter( Node n, Func<string, bool> on, int depth = 0 )
	{
		if ( n is null || depth > 4 || !Hold( n.Entry, on ) ) return null; if ( !n.Conduit ) return n;
		foreach ( var w in n.Ways ) if ( Hold( w.If, on ) && Enter( w.To, on, depth + 1 ) is { } to ) return to;
		return null;
	}

	/// <summary>
	/// The way she takes out of a node this update, and the node it comes to; null to stay. `open`: a branch window is open now; `ended`: what
	/// plays is within so many ticks of its end; `first`: the node's first update.
	/// </summary>
	public static (Way Way, Node To)? Next( Node n, Func<string, bool> on, Func<string, bool> open, Func<int, bool> ended, bool first )
	{
		foreach ( var w in n.Ways )
		{
			if ( (w.AfterFirst && first) || (w.AtEnd ? !ended( w.AtEndOffset ) : w.Window is not null && !open( w.Window )) || !Hold( w.If, on ) ) continue;
			if ( Enter( w.To, on ) is { } to ) return (w, to);
		}
		return null;
	}
}
