using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Frostbite3.Base;

/// <summary>
/// The textures of one material, read from the install on another thread before the material is made. Making a texture from what has been read takes
/// about a millisecond, reading it up to seventy: when a pack of shaders was ready, everything that had waited for it was read in one frame, and the
/// game stood still for up to four seconds (user, 2026-12-24; of 1,982 ms, 1,740 were reading texture arrays).
/// </summary>
sealed class TextureReads
{
	readonly Dictionary<string, Lazy<object>> wanted = new( StringComparer.OrdinalIgnoreCase );
	Task reading;

	/// <summary>All there, or not to be had: then making the material tries once more and says why.</summary>
	public bool Done => reading is null || reading.IsCompleted;

	/// <summary>Adds a texture; one that another material is reading at the moment is shared with it.</summary>
	public void Want( string key, Func<object> read, IEnumerable<TextureReads> others )
	{
		if ( wanted.ContainsKey( key ) ) return;
		foreach ( var o in others ) if ( o is not null && o.wanted.TryGetValue( key, out var same ) ) { wanted[key] = same; return; }
		wanted[key] = new( read );
	}

	public void Begin()
	{
		if ( wanted.Count == 0 ) return; var all = new List<Lazy<object>>( wanted.Values );
		reading = Background.Run( () => { foreach ( var one in all ) try { _ = one.Value; } catch ( Exception ) { } } );
	}

	static TextureReads current;
	/// <summary>Makes something with these at hand: the texture loaders look here before they read (<see cref="Of"/>). Main thread.</summary>
	public T With<T>( Func<T> make ) { var before = current; current = this; try { return make(); } finally { current = before; } }

	/// <summary>What has been read of a texture for the material being made right now; null for anything else.</summary>
	public static T Of<T>( string key ) where T : class
	{
		if ( current is null || !current.wanted.TryGetValue( key, out var one ) ) return null;
		try { return one.Value as T; } catch ( Exception ) { return null; }
	}
}
