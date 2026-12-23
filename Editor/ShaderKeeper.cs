using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Editor;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Keeps the shaders the mount compiles from one editor session to the next. s&amp;box clears its folder for shaders made by
/// game code at the first compile of every session and again when the game closes, so each start compiled Catalyst's 200-odd
/// shaders anew, a quarter of an hour. This copies every finished one aside, and puts it back just before the mount asks for
/// it: s&amp;box then finds its own compile in its own folder and checks it as it always does - same text, same compiler, same
/// include files - so one made by an older s&amp;box is compiled again, when it is needed and not before.
///
/// The copies live next to s&amp;box's folder, outside every project. They were in the project's .sbox/transient for a day
/// (2026-12-15), which was wrong twice over: after an engine update s&amp;box recompiled the whole folder while starting up,
/// and it offers what is in there to players who join. These are Catalyst's shaders, made on this PC from this PC's copy of
/// the game: never put them in a project. Safe to delete at any time.
/// </summary>
static class ShaderKeeper
{
	const long Limit = 3L << 30;   // bytes kept; the oldest go first

	static RealTimeUntil next = 5;
	static Task working;
	static readonly Dictionary<string, (long Size, DateTime Written)> seen = new();   // as of the last look; a file still growing is not copied
	static bool pruned;
	static Task cleared;

	static string Engine => Editor.FileSystem.Root?.GetFullPath( "/.source2" );
	static string Cache( string engine ) => Path.Combine( engine, "shadercache", "compiled" );
	static string Aside( string engine ) => Path.Combine( engine, "mec_shaders" );

	[EditorEvent.Frame]
	static void Tick()
	{
		FrostbiteShaders.Restore ??= Restore;
		FrostbiteShaders.IsKept ??= text => Engine is { } engine && System.IO.Directory.Exists( Path.Combine( Aside( engine ), FrostbiteShaders.KeptAs( text ) ) );
		if ( !next || working is { IsCompleted: false } ) return;
		next = 3;
		if ( Engine is not { } engine ) return;
		working = Task.Run( () => Copy( Path.Combine( Cache( engine ), "mec" ), Aside( engine ) ) );
	}

	/// <summary>Put a kept compile where s&amp;box is about to look for it. Main thread.</summary>
	static async Task Restore( string name, string text )
	{
		if ( Engine is not { } engine ) return;
		await (cleared ??= Clear());
		await Task.Run( () =>
		{
			try
			{
				var target = Path.Combine( Cache( engine ), name.ToLowerInvariant() + ".shader" );
				var kept = Path.Combine( Aside( engine ), FrostbiteShaders.KeptAs( text ), Path.GetFileName( target ) );
				if ( File.Exists( target + "_c" ) || !File.Exists( kept ) || !File.Exists( kept + "_c" ) ) return;
				System.IO.Directory.CreateDirectory( Path.GetDirectoryName( target ) );
				File.Copy( kept, target, true );
				File.Copy( kept + "_c", target + "_c", true );
			}
			catch ( IOException ) { }   // then it compiles, as without this
			catch ( UnauthorizedAccessException ) { }
		} );
	}

	/// <summary>s&amp;box clears its folder at the first thing compiled, whatever that is: let it be nothing at all, before anything is put back.</summary>
	static async Task Clear()
	{
		try { await Shader.CompileAsync( "mec_keeper", "// nothing to compile" ); }
		catch ( Exception ) { }   // it says so
	}

	static void Copy( string from, string to )
	{
		try
		{
			if ( !pruned ) { pruned = true; Prune( to ); }
			if ( !System.IO.Directory.Exists( from ) ) return;
			foreach ( var compiled in System.IO.Directory.EnumerateFiles( from, "*.shader_c", SearchOption.AllDirectories ) )
			{
				string source = compiled[..^2];
				var now = new FileInfo( compiled );
				if ( !File.Exists( source ) || now.Length == 0 || now.LastWriteTimeUtc < File.GetLastWriteTimeUtc( source ) ) continue;   // not compiled yet, or of an older text
				bool still = seen.TryGetValue( compiled, out var before ) && before == (now.Length, now.LastWriteTimeUtc);
				seen[compiled] = (now.Length, now.LastWriteTimeUtc);
				if ( !still ) continue;

				var folder = Path.Combine( to, FrostbiteShaders.KeptAs( File.ReadAllText( source ) ) );
				var target = Path.Combine( folder, Path.GetFileName( compiled ) );
				if ( File.Exists( target ) && File.GetLastWriteTimeUtc( target ) >= now.LastWriteTimeUtc ) continue;   // kept already; a newer one is a newer s&box's
				System.IO.Directory.CreateDirectory( folder );
				File.Copy( source, target[..^2], true );
				File.Copy( compiled, target + ".part", true );
				File.Move( target + ".part", target, true );
			}
		}
		catch ( IOException ) { }   // being written or cleared right now: the next look gets it
		catch ( UnauthorizedAccessException ) { }
	}

	static void Prune( string to )
	{
		if ( !System.IO.Directory.Exists( to ) ) return;
		long total = 0;
		foreach ( var d in new DirectoryInfo( to ).EnumerateDirectories().OrderByDescending( d => d.LastWriteTimeUtc ) )
		{
			total += d.EnumerateFiles().Sum( f => f.Length );
			if ( total > Limit ) d.Delete( true );
		}
	}
}
