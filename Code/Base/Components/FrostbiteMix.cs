using System;
using Frostbite3.Formats;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// The game's mix, one per scene: the HDR window everything with EnableHdr is placed in (<see cref="HdrWindow"/>), with the numbers of the
/// game's data. What plays tells it every frame how much power it gives (<see cref="Add"/>); it moves the window once a frame, from what it
/// was told the frame before. One-shots, Faith's sounds, the movers, the ambience and the billboards all go through it.
/// </summary>
public sealed class FrostbiteMix : GameObjectSystem<FrostbiteMix>
{
	HdrWindow window; FrostbiteFileSystem of; float power, told;

	public FrostbiteMix( Scene scene ) : base( scene ) => Listen( Stage.StartUpdate, -100, Update, "Frostbite.Mix" );

	/// <summary>The window, read from the game's data once a mount has its files (until then the numbers the game has).</summary>
	public HdrWindow Window => window ??= new HdrWindow();

	/// <summary>The window, with the numbers of this mount's game.</summary>
	public HdrWindow For( GameMount host )
	{
		if ( host?.Frostbite is { } fs && of != fs ) { of = fs; var read = HdrWindow.Read( fs ); if ( window is not null ) (read.Top, read.Bottom) = (window.Top, window.Bottom); window = read; }
		return Window;
	}

	/// <summary>Power heard this frame: 10^(level / 10) of an output with EnableHdr, summed.</summary>
	public void Add( float p ) { if ( p > 0 && float.IsFinite( p ) ) power += p; }

	/// <summary>
	/// Whether a sound is suspended: its loudest level has been under the window's bottom for <see cref="HdrWindow.SuspendAfter"/>
	/// seconds. <paramref name="below"/> is its own count of those seconds.
	/// </summary>
	public bool Suspended( ref float below, float loudest, float seconds )
	{
		below = Window.Within( loudest ) ? 0 : below + seconds; return below >= HdrWindow.SuspendAfter;
	}

	void Update() { told = power; power = 0; Window.Update( told, Time.Delta ); }

	/// <summary>The window as it stands, for the console.</summary>
	public string Status => $"HDR window: top {Window.Top:0.0} dB, bottom {Window.Bottom:0.0} dB, all heard {Window.Heard:0.0} dB (power {told:0.##e+0}); floor {Window.MinTop}, size {Window.Size}, headroom {Window.Headroom}, overshoot {Window.Overshoot}";
}
