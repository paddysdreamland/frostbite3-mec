using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Who of the enemies says what, and when. What there is to say, how important it is, how long nobody says it again and from how far it
/// is worth saying is Catalyst's (<see cref="VoiceRules"/>); this holds the conversations that are going on. Somebody who is speaking
/// is only interrupted by something more important; what is not waits a moment or is left out. So it is with the queues they share: one
/// conversation among all of them at a time, and one on the radio (the user heard them overlap, 2026-12-17). Only on the host, which tells
/// the others.
/// </summary>
[Alias( "Catalyst.CatalystVoices" )]
public sealed class CatalystVoices : GameObjectSystem<CatalystVoices>
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	sealed class Talk { public VoiceSaying Saying; public CatalystEnemy Guard, Second, Speaker; public GameObject Player; public Action Finished; public int Line; public float Until, Since; public bool Going, Report; public FrostbiteOneShots.Shot Shot; public string Said; }

	readonly List<Talk> talks = new(); readonly Dictionary<string, float> paused = new();
	public CatalystVoices( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 5, Update, "CatalystVoices" );

	/// <summary>What is being said, for looking on.</summary>
	public string Status => string.Join( ", ", talks.Where( t => t.Going ).Select( t => $"{Scene.GetAllComponents<CatalystEnemy>().ToList().IndexOf( t.Speaker ) + 1}: {t.Said}" ) );

	/// <summary>Something has happened that there may be words for (VO_AI_PlayerSpottedAbove). The last is what follows once it has been said.</summary>
	internal void Raise( string occasion, CatalystEnemy guard, GameObject player = null, Action finished = null, CatalystEnemy second = null )
	{
		if ( !Networking.IsHost || !guard.IsValid() || guard.Rules is not { } rules || !rules.Occasions.TryGetValue( occasion, out var o ) ) return;
		var can = o.Sayings.Where( s => May( s, guard, player ) ).ToList();
		// not every voice has every question: two only talk about what both of them have something to say to
		if ( second is not null ) can.RemoveAll( s => s.Lines.Any( l => l.Takes.ElementAtOrDefault( (l.Speaker == "Guard2" ? second : guard).VoiceNumber ) is null ) ); if ( can.Count == 0 ) return; if ( o.One ) can = [Game.Random.FromList( can )];
		foreach ( var s in can ) { talks.Add( new() { Saying = s, Guard = guard, Second = second, Player = player, Finished = finished, Until = Time.Now + s.Relevancy, Report = occasion.Contains( "To_Dispatch" ) || occasion.Contains( "ToDispatch" ) } ); finished = null; }
	}

	bool May( VoiceSaying s, CatalystEnemy guard, GameObject player )
	{
		if ( s.Pause is not null && paused.TryGetValue( s.Pause, out float last ) && Time.Now - last < s.PauseFor && Time.Now >= last ) return false; if ( s.NotBy.Any( n => guard.Template?.Contains( n, StringComparison.OrdinalIgnoreCase ) == true ) ) return false;
		foreach ( var (a, b, metres) in s.Within )
		{
			Vector3? At( string who ) => who switch { "Guard" => guard.WorldPosition, "Guard.ClosestFriendly" => guard.Friend?.WorldPosition, _ => (player.IsValid() ? player : Nearest( guard ))?.WorldPosition };
			if ( At( a ) is not { } x || At( b ) is not { } y || x.Distance( y ) > metres * Metre ) return false;
		}
		return true;
	}

	/// <summary>The player who is nearest: the game has only the one.</summary>
	GameObject Nearest( CatalystEnemy to ) => Scene.GetAllComponents<PlayerController>().OrderBy( p => p.WorldPosition.DistanceSquared( to.WorldPosition ) ).FirstOrDefault()?.GameObject ?? (Scene.Camera.IsValid() ? Scene.Camera.GameObject : null);

	/// <summary>Whether the queues it goes through have room for it. What is less important makes room; otherwise it may try again later, or not.</summary>
	bool Room( Talk t, out bool later )
	{
		later = false; if ( t.Guard.Rules is not { } rules ) return false; var yield = new List<Talk>();
		foreach ( var queue in t.Saying.Lines.Select( l => l.Queue ).Where( q => q is not null ).Distinct() )
		{
			if ( rules.Queues.GetValueOrDefault( queue ) is not (> 0 and var most) ) continue;
			// those too far off to hear each other do not mind (ours: the game only has the guards about Faith)
			var held = talks.Where( o => o != t && (o.Going || o.Line > 0) && o.Saying.Lines.Any( l => l.Queue == queue ) && o.Guard.IsValid() && o.Guard.WorldPosition.Distance( t.Guard.WorldPosition ) < 80 * Metre ).OrderBy( o => o.Saying.Priority ).ToList();
			if ( held.Count < most ) continue; if ( held[0].Saying.Priority >= t.Saying.Priority ) { later = t.Saying.Waits && Time.Now < t.Until; return false; } yield.Add( held[0] );
		}
		foreach ( var o in yield ) { talks.Remove( o ); if ( o.Going && o.Speaker.IsValid() ) o.Speaker.Hush(); } return true;
	}

	CatalystEnemy Who( string speaker, Talk t ) => speaker switch
	{
		// alone, somebody reports themselves
		"Guard.ClosestFriendly" => t.Guard.Friend ?? (t.Report ? t.Guard : null), "Guard2" => t.Second,
		"Faith.ClosestEnemy" or "Global.LocalPlayer.ClosestEnemy" => Scene.GetAllComponents<CatalystEnemy>().Where( e => e.Health >= 1 ).OrderBy( e => e.WorldPosition.DistanceSquared( (t.Player.IsValid() ? t.Player : t.Guard.GameObject).WorldPosition ) ).FirstOrDefault(),
		_ => t.Guard,
	};

	void Update()
	{
		if ( !Networking.IsHost || talks.Count == 0 ) return;
		foreach ( var t in talks.ToList() ) if ( talks.Contains( t ) && !Step( t ) ) talks.Remove( t );
	}

	/// <summary>False once it is over or no longer worth saying.</summary>
	bool Step( Talk t )
	{
		if ( !t.Guard.IsValid() ) return false;
		if ( t.Going )
		{
			if ( !t.Speaker.IsValid() || t.Speaker.Health < 1 ) return false; float going = Time.Now - t.Since;
			// nobody hears it here, so it has no end of its own
			if ( t.Shot is null ? going < 1.5f : !t.Shot.Over && going < 15 ) return true;
			if ( t.Shot is not null && !t.Speaker.HasSaid( t.Shot ) ) return false;       // they were interrupted
			t.Going = false; t.Shot = null; if ( ++t.Line >= t.Saying.Lines.Count ) { t.Finished?.Invoke(); return false; }
			t.Until = Time.Now + MathF.Max( t.Saying.Relevancy, 3 );
		}
		if ( t.Line == 0 && !Room( t, out bool later ) ) return later;
		var line = t.Saying.Lines[t.Line]; if ( Who( line.Speaker, t ) is not { } speaker || speaker.Health < 1 ) return false;
		if ( talks.FirstOrDefault( o => o != t && o.Going && o.Speaker == speaker ) is { } other )
		{
			if ( other.Saying.Priority >= t.Saying.Priority ) return (t.Saying.Waits || t.Line > 0) && Time.Now < t.Until; talks.Remove( other );
		}
		else if ( speaker.Moans ) return (t.Saying.Waits || t.Line > 0) && Time.Now < t.Until;
		if ( t.Line == 0 && t.Saying.Pause is { } pause ) { if ( !May( t.Saying, t.Guard, t.Player ) ) return false; paused[pause] = Time.Now; }
		var wave = line.Takes.Length == 1 ? line.Takes[0] : line.Takes.ElementAtOrDefault( speaker.VoiceNumber ); (t.Speaker, t.Going, t.Since) = (speaker, true, Time.Now);
		if ( wave is null ) { t.Since = float.MinValue; return true; }       // this voice has nothing for it
		t.Said = wave[(wave.LastIndexOf( '/' ) + 1)..].Replace( "vo_auto_", "" ); t.Shot = speaker.Voices( wave, line.Through, Game.Random.Float( line.From, line.To ) ); return true;
	}
}
