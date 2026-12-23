using System;
using System.Linq;
using System.Reflection;
using Editor;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Registers the mount's console commands (mec_*) in the editor when nothing else has. s&amp;box registers a game's commands for the
/// assemblies enrolled into that game; while Sandbox is the game, the mount's assembly is loaded (its types work) but not enrolled, so
/// a fresh session had none of its commands - and none of their saved values: the ambience played at its default 0.3, not the user's
/// 0.1 (2026-12-22, "way louder"). A hot-reload of the mount enrolled it, which is why they worked on 2026-12-21 and not on a quiet day.
/// Looked at every second: registered as the game's, with the game's saved values (config/convar/game.json), and moved on to the new
/// version after a hot-reload. Editor only; the packaged mount registers its own, as a mount.
/// </summary>
static class CommandRegistration
{
	const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
	const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	const string Sentinel = "mec_ambience_volume";

	static RealTimeUntil next;
	static Assembly registered;

	[EditorEvent.Frame]
	static void Tick()
	{
		if ( !next ) return;
		next = 1;
		try
		{
			var system = typeof( Sandbox.ConsoleSystem ).Assembly.GetType( "Sandbox.ConVarSystem" );
			if ( system?.GetField( "Members", Statics )?.GetValue( null ) is not System.Collections.IDictionary members ) return;
			var current = typeof( CatalystMount ).Assembly;
			if ( members[Sentinel] is { } known )
			{
				bool fresh = known.GetType().GetMethod( "IsFromAssembly", Instances )?.Invoke( known, new object[] { current } ) is true;
				if ( fresh || registered is null || registered == current ) return;   // up to date, or the engine's own
				system.GetMethod( "RemoveAssembly", Statics )?.Invoke( null, new object[] { registered } );   // ours, of a version before a hot-reload
			}
			system.GetMethod( "AddAssembly", Statics )?.Invoke( null, new object[] { current, "game", null } );
			registered = current;
			int count = members.Keys.Cast<object>().Count( k => k.ToString().StartsWith( "mec_" ) );
			Log.Info( $"Catalyst: registered the mount's {count} console commands (Sandbox is the game, which does not)" );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Catalyst: could not register the mount's console commands: {ex.Message}" );
			next = 30;
		}
	}
}
