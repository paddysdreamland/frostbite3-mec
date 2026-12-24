using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;
using Sandbox.UI;

namespace Frostbite3.Base;

/// <summary>
/// Shown while the mount lifts and compiles Catalyst's shaders on this machine - a first visit only, since every compiled
/// shader is cached on disk; reading those back shows nothing (<see cref="Mode"/>). Laid out after the user's mockup: Catalyst's activity icon, mirrored, with "Compiling
/// shaders... 16 / 22" beside it; a line running from the icon under the text that fills in the icon's red as shaders
/// finish (the rest a darker red); below, the shaders compiling now and the ones just finished, which fade away.
/// </summary>
/// <remarks>
/// <b>The animation is read from the player's install.</b> <c>UI/TextureMappings/ActivityIcon</c> is a
/// PamUIAnimatedTextureAsset: a FrameRate (30), the atlas <c>UI/TextureMappings/ActivityIconWin32</c>, and one MinUv/MaxUv
/// rectangle per frame (21), in an atlas packer's order. The game draws it from its executable's immediate-mode UI, so
/// where it sits is not in the data.
///
/// <b>One texture per frame, cut from the compressed atlas.</b> Cropping the atlas with layout (a one-frame window over the
/// whole sheet, moved every frame) twitched: the screen panel scales the UI to the window height and rounds each offset
/// separately, so the cut-out slid a pixel from frame to frame. Each frame is a 64 px tile with 3 px of bleed around it,
/// and the atlas is BC3, so a frame plus its bleed is whole 4x4 blocks: they are copied out of the top mip into a small
/// texture of their own - bytes moved, nothing decoded, no GPU readback. The icon is then one image at a fixed offset whose
/// picture changes, which layout has nothing to round.
///
/// <b>Colours are the icon's own:</b> its red is #B50E0E (the atlas, decoded offline); the unfinished part of the line is
/// that red at half brightness. The text is Lato Medium, Catalyst's interface font (ui/fonts/fontsources), from its
/// open-licence release in Assets/fonts. Every timer is a Time.Delta accumulator or RealTime.Now arithmetic - a stored
/// RealTimeSince has 16-second steps at the engine's clock values.
/// </remarks>
[Title( "Shader Compile Indicator" )]
[Category( "Catalyst" )]
[Icon( "autorenew" )]
[Alias( "Catalyst.ShaderCompileIndicator", "Frostbite3.MirrorsEdgeCatalyst.CatalystShaderCompileIndicator" )]
public sealed class FrostbiteShaderCompileIndicator : PanelComponent
{
	/// <summary>When it is shown: 0 never, 1 while shaders really compile, 2 also while compiled ones are read back from disk.</summary>
	public static int Mode { get; set; } = 1;

	/// <summary>Distance from the top left corner, in pixels at 1080p.</summary>
	[Property] public Vector2 Margin { get; set; } = new( 36, 36 );

	/// <summary>Length of the progress line past the icon until the title has been measured, in pixels at 1080p; after that
	/// the line runs exactly as far as the title does.</summary>
	[Property] public float LineLength { get; set; } = 225;

	/// <summary>Title size, in pixels at 1080p.</summary>
	[Property] public float TitleSize { get; set; } = 30;

	const float TitleGap = 12;
	float lineLength = -1;

	/// <summary>How long a finished shader stays in the list, fading over its last second.</summary>
	[Property] public float HistorySeconds { get; set; } = 4f;

	/// <summary>Most lines in the list.</summary>
	[Property] public int HistoryLines { get; set; } = 16;

	/// <summary>
	/// How long one shader has to take before it counts as compiling. s&amp;box does not say whether a compile was done or read back from its
	/// cache, only the time tells: on the machine this was measured on (2026-12-24) a pack took 18 seconds to compile and 1.3 to read.
	/// </summary>
	[Property] public float CompilingAfter { get; set; } = 5f;

	/// <summary>How long it stays when only quick ones follow and more are waiting, so that it does not come and go between slow ones.</summary>
	[Property] public float StaySeconds { get; set; } = 8f;

	[Property] public float MinimumSeconds { get; set; } = 1.5f;
	[Property] public float FadeSeconds { get; set; } = 0.4f;

	/// <summary>Show it all the time, for placing it.</summary>
	[Property] public bool Preview { get; set; }

	// Lato Medium answers to family "Lato" at weight 500 (its typographic family), not to "Lato Medium"
	const string Font = "Lato";
	const int FontWeight = 500;
	static readonly Color Red = Color.FromBytes( 0xB5, 0x0E, 0x0E );
	static readonly Color RedDark = Color.FromBytes( 0x5A, 0x07, 0x07 );
	const float Icon = 48, Arrow = 36, Line = 3, RowSize = 13.5f, RowHeight = 18, ListGap = 6;
	/// <summary>A frame of the atlas is 64 px, drawn at the icon's size.</summary>
	const float Shrink = Icon / 64;

	/// <summary>The frames, each its own texture, and where the frame sits inside it (the bleed before it).</summary>
	static (Texture Image, int OffsetX, int OffsetY, int Width, int Height)[] frames;
	static float frameRate = 30;
	static double nextTry;   // RealTime.Now; the mount may still be indexing (after a hotload, say), so a miss retries

	Panel root, iconBox, window, image, arrowWindow, arrow, track, fill, list;
	Label title;
	readonly List<Label> rows = new();
	float alpha, sinceBusy = 1000, phase, running, sinceCompiling = 1000;
	FrostbiteShaders.Activity current;
	int shownFrame = -1;

	protected override void OnAwake()
	{
		var screen = GameObject.Components.GetOrCreate<ScreenPanel>();
		screen.AutoScreenScale = true;
		screen.ScaleStrategy = ScreenPanel.AutoScale.ConsistentHeight;
		screen.ZIndex = 200;
		base.OnAwake();
	}

	/// <summary>The animation, from the install: frame rate, and each frame of the atlas cut into a texture of its own.</summary>
	static bool LoadData()
	{
		if ( frames is not null ) return true;
		if ( RealTime.Now < nextTry ) return false;
		nextTry = RealTime.Now + 2;
		try
		{
			if ( GameMount.Mounted is not GameMount mount || mount.Frostbite is not { } fs ) return false;
			var asset = fs.ReadEbx( "ui/texturemappings/activityicon" )?.Root;
			if ( asset is null ) return false;
			frameRate = Math.Max( 1, Convert.ToSingle( asset["FrameRate"] ?? 30 ) );
			string atlasName = asset["TextureAtlas"] is EbxPointer p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n : "ui/texturemappings/activityiconwin32";

			var (dds, header, format) = fs.ReadTextureDds( atlasName );
			if ( !format.Compressed ) throw new NotSupportedException( $"{atlasName} is {format.Name}, not block-compressed" );
			const int ddsHeader = 4 + 124 + 20;   // magic, DDS_HEADER, DX10 header: then the top mip
			int blocksPerRow = (header.Width + 3) / 4;

			var cut = new List<(Texture, int, int, int, int)>();
			foreach ( EbxObject info in asset.List( "TextureInfos" ) )
			{
				var min = info.Get<EbxObject>( "MinUv" ); var max = info.Get<EbxObject>( "MaxUv" );
				if ( min is null || max is null ) continue;
				int x0 = (int)MathF.Round( min.Get<float>( "x" ) * header.Width ), y0 = (int)MathF.Round( min.Get<float>( "y" ) * header.Height );
				int x1 = (int)MathF.Round( max.Get<float>( "x" ) * header.Width ), y1 = (int)MathF.Round( max.Get<float>( "y" ) * header.Height );

				// the whole blocks covering the frame (its bleed fills the rest)
				int bx0 = x0 / 4, by0 = y0 / 4, bx1 = (x1 + 3) / 4, by1 = (y1 + 3) / 4;
				int bw = bx1 - bx0, bh = by1 - by0, bytes = format.BlockBytes;
				var blocks = new byte[bw * bh * bytes];
				for ( int row = 0; row < bh; row++ )
					Array.Copy( dds, ddsHeader + ((by0 + row) * blocksPerRow + bx0) * bytes, blocks, row * bw * bytes, bw * bytes );

				var tile = new TextureResource { Type = TextureType.Tex2D, Width = bw * 4, Height = bh * 4, MipCount = 1 };
				var texture = TextureLoader.FromDds( TextureFormats.ToDds( tile, blocks, format ) );
				cut.Add( (texture, x0 - bx0 * 4, y0 - by0 * 4, bw * 4, bh * 4) );
			}
			if ( cut.Count > 0 ) frames = cut.ToArray();
		}
		catch ( Exception ex ) { Log.Warning( $"Catalyst: activity icon: {ex.Message}" ); }
		return frames is not null;
	}

	static bool Alive( Panel p ) => p is not null && !p.IsDeleting && p.Parent is not null;

	static Panel Box( Panel parent )
	{
		var p = new Panel( parent );
		p.Style.Position = PositionMode.Absolute;
		p.Style.PointerEvents = PointerEvents.None;
		return p;
	}

	static Label Text( Panel parent, float size )
	{
		var l = parent.AddChild<Label>();
		l.Style.Position = PositionMode.Absolute;
		l.Style.PointerEvents = PointerEvents.None;
		l.Style.FontFamily = Font;
		l.Style.FontWeight = FontWeight;
		l.Style.FontSize = Length.Pixels( size );
		l.Style.FontColor = Color.White;
		l.Style.WhiteSpace = WhiteSpace.NoWrap;
		l.Style.TextShadow = new ShadowList { new Shadow { OffsetX = 0, OffsetY = 1, Blur = 2, Color = Color.Black.WithAlpha( 0.75f ) } };
		return l;
	}

	bool Build()
	{
		// rebuilt whole if any part is gone (a hotload keeps the old fields)
		if ( Alive( root ) && Alive( image ) && Alive( arrow ) && Alive( fill ) && Alive( title ) ) return true;
		if ( Panel is null || !LoadData() ) return false;
		Panel.Style.PointerEvents = PointerEvents.None;
		root?.Delete( true );
		rows.Clear();
		shownFrame = -1;
		lineLength = -1;

		root = Box( Panel );

		// The header row is one box the icon's height: the icon and the line both hang off its edges, so the line's
		// bottom and the icon's bottom are the same edge and round to the same pixel.
		var header = Box( root );
		header.Style.Left = 0; header.Style.Top = 0;
		header.Style.Width = Length.Pixels( Icon + LineLength );
		header.Style.Height = Length.Pixels( Icon );

		// the line first, so the icon draws over its start: it begins under the icon, leaving no seam where they meet
		track = Box( header );
		track.Style.Left = Length.Pixels( Icon / 2 );
		track.Style.Bottom = 0;
		track.Style.Width = Length.Pixels( Icon / 2 + LineLength );
		track.Style.Height = Length.Pixels( Line );
		track.Style.BackgroundColor = RedDark;
		fill = Box( track );
		fill.Style.Left = 0; fill.Style.Top = 0; fill.Style.Bottom = 0;
		fill.Style.BackgroundColor = Red;

		// the icon: a window its size, mirrored so its rounded side faces the other way, onto the current frame's own texture
		iconBox = Box( header );
		iconBox.Style.Left = 0; iconBox.Style.Top = 0; iconBox.Style.Bottom = 0;
		iconBox.Style.Width = Length.Pixels( Icon );
		window = Box( iconBox );
		window.Style.Left = 0; window.Style.Top = 0; window.Style.Right = 0; window.Style.Bottom = 0;
		window.Style.Overflow = OverflowMode.Hidden;
		window.Style.Set( "transform", "scaleX(-1)" );
		var f0 = frames[0];
		image = Box( window );
		image.Style.Left = Length.Pixels( -f0.OffsetX * Shrink );
		image.Style.Top = Length.Pixels( -f0.OffsetY * Shrink );
		image.Style.Width = Length.Pixels( f0.Width * Shrink );
		image.Style.Height = Length.Pixels( f0.Height * Shrink );
		image.Style.BackgroundRepeat = BackgroundRepeat.NoRepeat;
		image.Style.BackgroundSizeX = Length.Percent( 100 );
		image.Style.BackgroundSizeY = Length.Percent( 100 );

		// The arrow on top, not mirrored, so it turns the way the game turns it: the same frame, only its centre,
		// centred over the mirrored tile underneath. Both are the same red, so only the tile's edges come from below.
		float inset = (Icon - Arrow) / 2;
		arrowWindow = Box( iconBox );
		arrowWindow.Style.Left = Length.Pixels( inset );
		arrowWindow.Style.Top = Length.Pixels( inset );
		arrowWindow.Style.Width = Length.Pixels( Arrow );
		arrowWindow.Style.Height = Length.Pixels( Arrow );
		arrowWindow.Style.Overflow = OverflowMode.Hidden;
		arrow = Box( arrowWindow );
		arrow.Style.Left = Length.Pixels( -f0.OffsetX * Shrink - inset );
		arrow.Style.Top = Length.Pixels( -f0.OffsetY * Shrink - inset );
		arrow.Style.Width = Length.Pixels( f0.Width * Shrink );
		arrow.Style.Height = Length.Pixels( f0.Height * Shrink );
		arrow.Style.BackgroundRepeat = BackgroundRepeat.NoRepeat;
		arrow.Style.BackgroundSizeX = Length.Percent( 100 );
		arrow.Style.BackgroundSizeY = Length.Percent( 100 );

		// the title, centred on the icon's height: a flex box that tall, the label inside it
		var titleBox = Box( header );
		titleBox.Style.Left = Length.Pixels( Icon + TitleGap );
		titleBox.Style.Top = 0; titleBox.Style.Bottom = 0;
		titleBox.Style.Display = DisplayMode.Flex;
		titleBox.Style.AlignItems = Align.Center;
		title = Text( titleBox, TitleSize );
		title.Style.Position = PositionMode.Relative;

		list = Box( root );
		list.Style.Left = 0;
		list.Style.Top = Length.Pixels( Icon + ListGap );
		return true;
	}

	protected override void OnUpdate()
	{
		int requested = FrostbiteShaders.Requested, finished = Math.Min( FrostbiteShaders.Finished, requested );
		if ( finished >= requested ) sinceCompiling = 1000;   // all there: what a next district asks for is judged by itself
		bool busy = Preview || (finished < requested && Mode switch { <= 0 => false, 1 => Compiling(), _ => true });
		sinceBusy = busy ? 0 : MathF.Min( sinceBusy + Time.Delta, 1000 );

		float wanted = sinceBusy < MinimumSeconds ? 1 : 0;
		float step = FadeSeconds > 0 ? Time.Delta / FadeSeconds : 1;
		alpha = alpha < wanted ? MathF.Min( alpha + step, wanted ) : MathF.Max( alpha - step, wanted );

		if ( alpha <= 0 && !Alive( root ) ) return;   // nothing to show yet, nothing to make
		if ( !Build() ) return;
		root.Style.Opacity = alpha;
		if ( alpha <= 0 ) return;
		root.Style.Left = Length.Pixels( Margin.x );
		root.Style.Top = Length.Pixels( Margin.y );

		phase = (phase + Time.Delta * frameRate) % frames.Length;
		int index = Math.Clamp( (int)phase, 0, frames.Length - 1 );
		if ( index != shownFrame )
		{
			shownFrame = index;
			var f = frames[index];
			image.Style.BackgroundImage = f.Image;
			arrow.Style.BackgroundImage = f.Image;
			// every frame has the same bleed, so these stay put; set anyway in case one did not
			image.Style.Left = Length.Pixels( -f.OffsetX * Shrink );
			image.Style.Top = Length.Pixels( -f.OffsetY * Shrink );
			arrow.Style.Left = Length.Pixels( -f.OffsetX * Shrink - (Icon - Arrow) / 2 );
			arrow.Style.Top = Length.Pixels( -f.OffsetY * Shrink - (Icon - Arrow) / 2 );
		}

		title.Text = requested > 0 && finished < requested ? $"COMPILING SHADERS {finished} / {requested}" : "COMPILING SHADERS";

		// the line runs from under the icon to the end of the title: measured off the laid-out label, in 1080p pixels
		float measured = title.Box.Rect.Width / MathF.Max( title.ScaleToScreen, 0.0001f );
		float length = measured > 1 ? MathF.Round( TitleGap + measured ) : LineLength;
		if ( MathF.Abs( length - lineLength ) >= 1 )
		{
			lineLength = length;
			track.Style.Width = Length.Pixels( Icon / 2 + lineLength );
			track.Parent.Style.Width = Length.Pixels( Icon + lineLength );
		}
		float progress = requested > 0 ? (float)finished / requested : (Preview ? 0.6f : 0);
		fill.Style.Width = Length.Pixels( MathF.Round( Icon / 2 + lineLength * progress ) );

		UpdateList();
	}

	/// <summary>
	/// Whether s&amp;box is compiling rather than reading back: the one shader it is at has taken longer than reading takes, or one did just now.
	/// A frame counts for a tenth of a second at most, so that a loading city's long frames are not taken for a compile.
	/// </summary>
	bool Compiling()
	{
		var now = FrostbiteShaders.Current;
		if ( !ReferenceEquals( now, current ) ) { current = now; running = 0; }
		if ( now is not null ) running += MathF.Min( Time.Delta, 0.1f );
		sinceCompiling = now is not null && running >= CompilingAfter ? 0 : MathF.Min( sinceCompiling + Time.Delta, 1000 );
		return sinceCompiling < StaySeconds;
	}

	void UpdateList()
	{
		var recent = FrostbiteShaders.RecentActivity( HistorySeconds );
		// s&box compiles one shader at a time, in the order asked: the oldest one waiting is the one compiling, the rest queue
		var waiting = recent.Where( a => a.State == "Compiling" ).OrderBy( a => a.At ).ToList();
		var lines = recent.Where( a => a.State != "Compiling" ).OrderBy( a => a.At )   // finished, oldest at the top
			.TakeLast( Math.Max( 0, HistoryLines - 1 ) ).ToList();
		if ( waiting.Count > 0 )
			lines.Add( new FrostbiteShaders.Activity { Leaf = waiting[0].Leaf, State = waiting.Count > 1 ? $"Compiling ({waiting.Count - 1} queued)" : "Compiling", At = waiting[0].At } );
		if ( Preview && lines.Count == 0 )
			lines = new() { new() { Leaf = "SS_Object", State = "Compiling", At = RealTime.Now }, new() { Leaf = "SS_Object_Glass", State = "Done", At = RealTime.Now } };
		while ( rows.Count < lines.Count ) rows.Add( Text( list, RowSize ) );
		double now = RealTime.Now;
		for ( int i = 0; i < rows.Count; i++ )
		{
			var row = rows[i];
			if ( i >= lines.Count ) { row.Style.Opacity = 0; continue; }
			var a = lines[i];
			row.Text = $"{a.Leaf} – {a.State}";
			row.Style.Top = Length.Pixels( i * RowHeight );
			row.Style.Left = 0;
			float age = (float)(now - a.At);
			row.Style.Opacity = a.State.StartsWith( "Compiling" ) ? 1 : Math.Clamp( HistorySeconds - age, 0, 1 );   // the last second fades
		}
	}

	/// <summary>This scene's indicator, made if it has none: called whenever the mount has shaders to compile.</summary>
	public static FrostbiteShaderCompileIndicator Ensure( Scene scene )
	{
		if ( scene is null || !scene.IsValid() ) return null;
		var existing = scene.GetAllComponents<FrostbiteShaderCompileIndicator>().FirstOrDefault( i => !i.Preview );
		if ( existing is not null ) return existing;
		var go = new GameObject( scene, true, "Catalyst Shader Indicator" ) { NetworkMode = NetworkMode.Never };
		go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.Hidden;
		return go.AddComponent<FrostbiteShaderCompileIndicator>();
	}
}
