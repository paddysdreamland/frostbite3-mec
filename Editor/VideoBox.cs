using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Editor;
using Sandbox;

using Frostbite3.Base;
using Frostbite3.Formats;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Plays the game's videos. The screens' films are decoded picture by picture; a cutscene is given to s&amp;box's own player, which wants a
/// file: that lies in the engine's folder for temporary things (.source2/mec_viewer) while the cutscene is shown, and is deleted after it.
/// The sound comes from here for both, in step with the picture.
/// </summary>
sealed class VideoBox : PictureBox
{
	/// <summary>Something about the video is known now that was not: it is open, or its sound is.</summary>
	public Action Changed;
	public CatalystAssets.Video Video { get; private set; }
	public bool Playing { get; set; } = true;
	/// <summary>1, or slower.</summary>
	public float Rate = 1;
	public bool Mute;
	/// <summary>Which of its sounds is heard.</summary>
	public int Voice { get; private set; }
	/// <summary>Why there is no sound, if there should be one.</summary>
	public string VoiceTrouble { get; private set; }

	/// <summary>Seconds into it.</summary>
	public double Time { get => time; set { if ( Video is null ) return; time = Math.Clamp( value, 0, Math.Max( Video.Length - 0.05, 0 ) ); wound = true; } }

	double time; bool wound; int shown; string file; VideoPlayer player; float sought; Task<uint[]> picture; Pixmap screen;
	SoundSamples voice; SoundStream stream; SoundHandle sound; long cursor; short[] row;

	const string Folder = "mec_viewer";
	static BaseFileSystem Temporary => Editor.FileSystem.Temporary;

	public VideoBox( Widget parent ) : base( parent )
	{
		// what an editor that ended in the middle of one left behind
		try { Temporary.CreateDirectory( Folder ); foreach ( var f in Temporary.FindFile( Folder, "*.webm" ) ) Delete( $"{Folder}/{f}" ); } catch { }
	}

	public override void OnDestroyed() { base.OnDestroyed(); Close(); }

	/// <summary>The player lets go of its file a moment after it is done with, so more than once; what is left even then the next window deletes.</summary>
	static async void Delete( string file )
	{
		for ( int i = 0; i < 20 && file is not null; i++ ) { try { if ( !Temporary.FileExists( file ) ) return; Temporary.DeleteFile( file ); return; } catch { } await Task.Delay( 250 ); }
	}

	public void Close()
	{
		shown++; Quiet(); voice = null; VoiceTrouble = null; Video = null; Voice = 0; time = 0; wound = false; picture = null; screen = null;
		player?.Dispose(); player = null; Delete( file ); file = null; Show( (Pixmap)null, "" );
	}

	/// <summary>Shows another one from its beginning. Reading it takes a moment, a cutscene up to a few seconds.</summary>
	public async void Open( string name )
	{
		Close(); int mine = shown; Playing = true; Show( null, "reading the film" ); string written = null;
		try
		{
			await Task.Delay( 150 ); if ( mine != shown ) return;             // somebody runs through the list with the arrow keys
			var v = await Task.Run( () =>
			{
				if ( CatalystAssets.OpenVideo( name ) is not { } open ) return null; if ( !open.IsFile ) return open;
				written = $"{Folder}/{Guid.NewGuid():N}.webm"; using var to = Temporary.OpenWrite( written, FileMode.Create ); open.WriteTo( to ); return open;
			} );
			if ( mine != shown || !IsValid ) { Delete( written ); return; }
			if ( v is null ) { Show( null, "cannot be read" ); return; }
			file = written; Video = v; Zoom();
			if ( v.IsFile ) { player = new VideoPlayer { Muted = true, OnTextureData = Take }; player.Play( Temporary, file ); }
			Changed?.Invoke(); Hear( 0 );
		}
		catch ( Exception ex ) { Delete( written ); if ( mine == shown && IsValid ) Show( null, ex.Message ); }
	}

	/// <summary>Another of its sounds.</summary>
	public async void Hear( int which )
	{
		Quiet(); voice = null; VoiceTrouble = null; Voice = which; if ( Video is not { } v || which >= v.Sounds.Count ) return; int mine = shown;
		try
		{
			var read = await Task.Run( () => v.Sound( which ) ); if ( mine != shown || which != Voice || !IsValid ) return;
			voice = read; if ( read is null ) VoiceTrouble = "its sound cannot be read";
		}
		catch ( Exception ex ) { if ( mine == shown ) VoiceTrouble = "its sound cannot be read: " + ex.Message; }
		if ( mine == shown ) Changed?.Invoke();
	}

	void Take( ReadOnlySpan<byte> pixels, Vector2 size ) => Take( pixels, (int)size.x, (int)size.y );
	void Take( ReadOnlySpan<byte> pixels, int width, int height )
	{
		if ( screen is null || screen.Width != width || screen.Height != height ) screen = new Pixmap( width, height );
		screen.UpdateFromPixels( pixels, width, height, ImageFormat.RGBA8888 ); Show( screen, null );
	}

	/// <summary>Once a frame.</summary>
	/// <param name="seen">whether anybody can see it: it stands still if not</param>
	public void Tick( bool seen )
	{
		FrostbiteStreams.Tick(); if ( Video is null ) return;
		if ( !seen ) { Quiet(); if ( player is { IsPaused: false } ) player.Pause(); return; }
		if ( player is not null ) File(); else Pictures();
		Speak();
	}

	/// <summary>A cutscene: the player keeps the time, except for slow motion, which it does not know. There it is held until it is due again.</summary>
	void File()
	{
		if ( wound ) { if ( RealTime.Now - sought > 0.08f ) { player.Seek( (float)time ); sought = RealTime.Now; wound = false; } }
		else if ( Playing && Rate < 1 ) time += RealTime.Delta * Rate;
		else if ( Playing && RealTime.Now - sought > 0.15f && player.PlaybackTime > 0 ) time = player.PlaybackTime;
		bool run = Playing && (Rate >= 1 || player.PlaybackTime < time); if ( run == player.IsPaused ) { if ( run ) player.Resume(); else player.Pause(); }
		player.Present();
		if ( Playing && time >= Video.Length - 0.06 ) { Playing = false; Changed?.Invoke(); }
	}

	/// <summary>A screen's film: over and over, as on the screens.</summary>
	void Pictures()
	{
		if ( Playing && !wound ) { time += RealTime.Delta * Rate; if ( time >= Video.Length ) time %= Video.Length; } wound = false;
		if ( picture is { IsCompleted: false } ) return;
		if ( picture is { IsCompletedSuccessfully: true, Result: { } pixels } ) Take( System.Runtime.InteropServices.MemoryMarshal.AsBytes( pixels.AsSpan() ), Video.Width, Video.Height );
		var v = Video; double at = time; picture = Task.Run( () => v.Picture( at ) );
	}

	/// <summary>Keeps the sound where the picture is. It starts over with the film, however long the recording is, as in the game.</summary>
	void Speak()
	{
		if ( voice is null || Mute || !Playing || Rate <= 0 ) { Quiet(); return; }
		int frames = voice.Data.Length / 2, round = Math.Max( (int)(Video.Length * voice.Rate), 1 ); long now = (long)(time * voice.Rate);
		if ( stream is null ) { stream = FrostbiteStreams.Rent( voice.Rate, 2 ); row = new short[voice.Rate / 4 & ~1]; cursor = now; }
		long heard = cursor - stream.QueuedSampleCount; double off = heard - now; if ( !Video.IsFile ) off -= Math.Round( off / round ) * round; if ( Math.Abs( off ) > voice.Rate / 6 ) { Quiet(); return; }   // wound: afresh next frame
		for ( int guard = 0; guard < 4; guard++ )
		{
			int count = Math.Min( Math.Min( voice.Rate / 8 - stream.QueuedSampleCount, stream.MaxWriteSampleCount ), row.Length / 2 ); if ( count < 128 ) break;
			for ( int i = 0; i < count; i++ ) { long at = cursor + i; if ( !Video.IsFile ) at %= round; bool any = at >= 0 && at < frames; row[i * 2] = any ? voice.Data[at * 2] : (short)0; row[i * 2 + 1] = any ? voice.Data[at * 2 + 1] : (short)0; }
			stream.WriteData( row.AsSpan( 0, count * 2 ) ); cursor += count;
		}
		if ( sound is null ) { sound = stream.Play( 1 ); if ( sound is not null ) { sound.ListenLocal = true; sound.SpacialBlend = 0; sound.DistanceAttenuation = false; sound.ReverbEnabled = false; sound.OcclusionEnabled = false; sound.DopplerScale = 0; } }
		if ( sound.IsValid() ) sound.Pitch = Rate;
	}

	void Quiet() { if ( stream is not null ) FrostbiteStreams.Return( stream, sound ); stream = null; sound = null; }
}
