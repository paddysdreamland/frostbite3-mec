using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Editor;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// Looks through the install: animations on any character, outfits, models, textures, videos, sounds. Whatever is noteworthy can be given
/// a line of text, which goes into catalyst_notes.txt in the project's folder: names and words only, nothing of the game's.
/// </summary>
[Dock( "Editor", "Catalyst Assets", "travel_explore" )]
public sealed class AssetWindow : Widget
{
	enum Sort { Animations, Characters, Models, Textures, Videos, Sounds }
	sealed record Row( Sort Sort, string Name, string Kind = null ) { public string Short => Name[(Name.LastIndexOf( '/' ) + 1)..]; public bool Dim => Kind is not (null or "Raw" or "Dct" or "Vbr" or "Curve"); /* curve clips decode too (AntClip.ReadCurve) */ }

	readonly Dictionary<Sort, List<Row>> rows = new(); Sort sort = Sort.Animations; string search = "";
	ListView list; Label count, title, about; LineEdit note; AssetStage stage; PictureBox picture; VideoBox video; Widget player; ComboBox wearer, part, voice; FloatSlider scrub; Label on, clock; Button play, travel, loop, mute;
	CatalystAssets.Animations animations; CatalystAssets.Clip clip; Row shown; SoundHandle sound; string character = DefaultCharacter; bool waiting = true;
	const string DefaultCharacter = "characters/customizations/enemy/c_protector";

	string built;
	/// <summary>Which code this is: another one after the mount was changed while the window is open.</summary>
	string Code => $"{GetType().Assembly.GetName().Version} {typeof( CatalystAssets ).Assembly.GetName().Version}";

	public AssetWindow( Widget parent ) : base( parent )
	{
		MinimumSize = new Vector2( 700, 400 ); WindowTitle = "Catalyst Assets"; SetWindowIcon( "travel_explore" );
		Layout = Layout.Column(); Layout.Margin = 4; Layout.Spacing = 4; Build();
	}

	/// <summary>An open window outlives a change of its code, but without whatever the new code adds to it: so it is put together anew.</summary>
	[EditorEvent.Hotload]
	void Renew()
	{
		if ( built == Code ) return; var last = shown;
		if ( sound.IsValid() ) sound.Stop(); shown = null; clip = null; animations = null; rows.Clear(); waiting = true; character = DefaultCharacter; sort = last?.Sort ?? Sort.Animations; search = "";
		Layout.Clear( true ); Build();
		if ( CatalystAssets.Ready ) { waiting = false; Wearers(); if ( last is not null ) Show( last ); }
	}

	void Build()
	{
		built = Code;

		var top = Layout.AddRow(); top.Spacing = 6;
		var tabs = new SegmentedControl( this ); foreach ( var s in Enum.GetValues<Sort>() ) tabs.AddOption( s.ToString(), s switch { Sort.Animations => "directions_run", Sort.Characters => "person", Sort.Models => "view_in_ar", Sort.Textures => "texture", Sort.Videos => "movie", _ => "volume_up" } );
		tabs.SelectedIndex = (int) sort; tabs.OnSelectedChanged = s => { sort = Enum.Parse<Sort>( s ); Fill(); }; top.Add( tabs );
		var find = new LineEdit( this ) { PlaceholderText = "Search; several words narrow it down", ClearButtonEnabled = true, MinimumWidth = 220 }; find.TextChanged += t => { search = t; Fill(); }; top.Add( find, 1 );
		count = new Label( this ) { Color = Theme.Text.WithAlpha( 0.6f ) }; top.Add( count );

		var split = Layout.Add( new Splitter( this ), 1 ); split.IsHorizontal = true;
		list = new ListView( this ) { ItemSize = new Vector2( 0, 22 ), ItemSpacing = 0, Margin = 0 }; list.ItemPaint = PaintRow; list.ItemSelected = o => { if ( o is Row r ) Show( r ); }; list.ItemActivated = o => { if ( o is Row { Sort: Sort.Sounds } r ) Show( r ); };
		split.AddWidget( list ); split.SetStretch( 0, 2 );

		var right = new Widget( this ) { Layout = Layout.Column() }; right.Layout.Spacing = 4; split.AddWidget( right ); split.SetStretch( 1, 5 );
		title = right.Layout.Add( new Label.Subtitle( "" ) ); title.TextSelectable = true;
		about = right.Layout.Add( new Label( "" ) { WordWrap = true, Color = Theme.Text.WithAlpha( 0.7f ) } ); about.TextSelectable = true;
		stage = right.Layout.Add( new AssetStage( right ), 1 ); stage.Failed = m => about.Text = m;
		picture = right.Layout.Add( new PictureBox( right ) { Visible = false }, 1 );
		video = right.Layout.Add( new VideoBox( right ) { Visible = false }, 1 ); video.Changed = AboutVideo;

		player = right.Layout.Add( new Widget( right ) { Layout = Layout.Row() } ); player.Layout.Spacing = 6;
		play = player.Layout.Add( new Button( "Pause", "pause" ) ); play.Clicked = () => { if ( Films ) { if ( !video.Playing && video.Video is { } v && video.Time >= v.Length - 0.1 ) video.Time = 0; video.Playing = !video.Playing; } else stage.Playing = !stage.Playing; Buttons(); };
		scrub = player.Layout.Add( new FloatSlider( player ) { Minimum = 0, Maximum = 1, Step = 0.001f }, 1 ); scrub.OnValueEdited = () => { if ( Films ) { video.Playing = false; if ( video.Video is { } v ) video.Time = scrub.Value * v.Length; } else { stage.Playing = false; stage.Share = scrub.Value; } Buttons(); };
		clock = player.Layout.Add( new Label( "" ) { MinimumWidth = 90, Color = Theme.Text.WithAlpha( 0.7f ) } );
		travel = player.Layout.Add( new Button( "Travel" ) { IsToggle = true, ToolTip = "Let the clip carry the character along and turn it, as it does in the game" } ); travel.Toggled = () => stage.Travels = travel.IsChecked;
		loop = player.Layout.Add( new Button( "Slow" ) { IsToggle = true, ToolTip = "A quarter of the speed" } ); loop.Toggled = () => stage.Rate = video.Rate = loop.IsChecked ? 0.25f : 1;
		mute = player.Layout.Add( new Button( "Mute", "volume_off" ) { IsToggle = true } ); mute.Toggled = () => video.Mute = mute.IsChecked;
		voice = player.Layout.Add( new ComboBox( player ) { MinimumWidth = 180, ToolTip = "The language, or the recording the game plays with this film" } );
		part = player.Layout.Add( new ComboBox( player ) { MinimumWidth = 230, ToolTip = "The game often plays only parts of a clip: pick one to see just that, at the speed it has there" } );
		on = player.Layout.Add( new Label( "on" ) ); wearer = player.Layout.Add( new ComboBox( player ) { MinimumWidth = 180 } );

		var bottom = right.Layout.AddRow(); bottom.Spacing = 6;
		note = bottom.Add( new LineEdit( right ) { PlaceholderText = "Note for this one, Enter saves it" }, 1 ); note.ReturnPressed += SaveNote;
		bottom.Add( new Button( "Save note", "edit_note" ) { Clicked = SaveNote } ); bottom.Add( new Button( "Copy name", "content_copy" ) { Clicked = () => { if ( shown is not null ) EditorUtility.Clipboard.Copy( shown.Name ); } } );
		ReadNotes(); Fill();
	}

	public override void OnDestroyed() { base.OnDestroyed(); animations = null; if ( sound.IsValid() ) sound.Stop(); }

	[EditorEvent.Frame]
	void Frame()
	{
		if ( waiting && CatalystAssets.Ready && Visible ) { waiting = false; rows.Clear(); Wearers(); Fill(); }
		if ( !CatalystAssets.Ready && !waiting ) { waiting = true; animations = null; rows.Clear(); Fill(); }
		if ( sort == Sort.Animations && stage.Playing && Visible ) scrub.Value = stage.Share;
		video.Tick( Visible && video.Visible );
		if ( Films && video.Video is { } v ) { if ( video.Playing ) scrub.Value = (float)(video.Time / v.Length); clock.Text = $"{Minutes( video.Time )} / {Minutes( v.Length )}"; }
	}

	/// <summary>Whether the bar under the picture is a video's; else it is an animation's.</summary>
	bool Films => video.Visible;
	static string Minutes( double s ) => $"{(int)s / 60}:{s % 60:00.0}";

	void Bar()
	{
		player.Visible = Films || sort == Sort.Animations; travel.Visible = part.Visible = on.Visible = wearer.Visible = !Films; clock.Visible = Films; voice.Visible = mute.Visible = Films && video.Video is { Sounds.Count: > 0 }; Buttons();
	}

	/// <summary>What is known about the video, once it is open and again once its sound is.</summary>
	void AboutVideo()
	{
		if ( shown?.Sort != Sort.Videos || video.Video is not { } v || v.Name != shown.Name ) return;
		about.Text = $"{v.Name}\n{v.Sizes[0]}, {v.Length:0.0} s, {v.PicturesPerSecond:0.##} pictures a second" + (v.Sizes.Count > 1 ? $"; also as {string.Join( ", ", v.Sizes.Skip( 1 ) )}" : "")
			+ (v.Sounds.Count == 0 ? "\nsilent: the game plays no sound with it" : "") + (v.Music is { } music ? $"\nmusic {music}" : "") + (video.VoiceTrouble is { } trouble ? "\n" + trouble : "");
		if ( !ReferenceEquals( voiced, v ) )
		{
			voiced = v; voice.Clear(); int i = 0; foreach ( var s in v.Sounds ) { int which = i++; voice.AddItem( s[(s.LastIndexOf( '/' ) + 1)..], null, () => { if ( video.Voice != which ) video.Hear( which ); } ); }
			if ( v.Sounds.Count > 0 ) voice.CurrentIndex = 0; Bar();
		}
		Buttons();
	}
	CatalystAssets.Video voiced;

	void Wearers()
	{
		wearer.Clear(); int at = 0, pick = 0;
		foreach ( var c in CatalystAssets.Characters.OrderBy( c => c[(c.LastIndexOf( '/' ) + 1)..] ) ) { if ( c.Equals( DefaultCharacter, StringComparison.OrdinalIgnoreCase ) ) pick = at; at++; wearer.AddItem( c[(c.LastIndexOf( "/c_" ) + 3)..].Replace( '_', ' ' ), null, () => { if ( character == c ) return; character = c; if ( shown is { Sort: Sort.Animations } r ) Show( r ); } ); }
		wearer.CurrentIndex = pick;
	}

	List<Row> Rows( Sort s )
	{
		if ( rows.TryGetValue( s, out var known ) ) return known;
		if ( !CatalystAssets.Ready ) return [];
		return rows[s] = s switch
		{
			Sort.Animations => (animations ??= CatalystAssets.OpenAnimations()).Names.Select( n => new Row( s, n.Name, n.Kind ) ).ToList(),
			Sort.Characters => CatalystAssets.Characters.Select( n => new Row( s, n ) ).ToList(), Sort.Models => CatalystAssets.Models.Select( n => new Row( s, n ) ).ToList(),
			Sort.Textures => CatalystAssets.Textures.Select( n => new Row( s, n ) ).ToList(), Sort.Videos => CatalystAssets.Videos.Select( n => new Row( s, n ) ).ToList(), _ => CatalystAssets.Sounds.Select( n => new Row( s, n ) ).ToList(),
		};
	}

	void Fill()
	{
		if ( list is null || player is null ) return; Bar();
		var words = search.Split( ' ', StringSplitOptions.RemoveEmptyEntries ); var all = Rows( sort ); bool noted = words.Any( w => w == "*" ); words = words.Where( w => w != "*" ).ToArray();
		var found = all.Where( r => words.All( w => r.Name.Contains( w, StringComparison.OrdinalIgnoreCase ) ) && (!noted || notes.ContainsKey( Key( r ) )) ).ToList();
		list.SetItems( found ); count.Text = CatalystAssets.Ready ? $"{found.Count:n0} of {all.Count:n0}" : "waiting for the Catalyst mount: enable it once, e.g. by opening the city";
	}

	void PaintRow( VirtualWidget w )
	{
		if ( w.Object is not Row r ) return; var rect = w.Rect;
		if ( w.Selected || w.Hovered ) { Paint.ClearPen(); Paint.SetBrush( w.Selected ? Theme.Primary.WithAlpha( 0.5f ) : Theme.Text.WithAlpha( 0.06f ) ); Paint.DrawRect( rect, 2 ); }
		bool has = notes.ContainsKey( Key( r ) ); if ( has ) { Paint.SetPen( Theme.Yellow ); Paint.DrawIcon( new Rect( rect.Left + 4, rect.Top, 14, rect.Height ), "edit_note", 14, TextFlag.Center ); }
		Paint.SetDefaultFont(); Paint.SetPen( Theme.Text.WithAlpha( r.Dim ? 0.35f : 0.95f ) ); Paint.DrawText( rect.Shrink( 22, 0, r.Dim ? 60 : 4, 0 ), r.Short, TextFlag.LeftCenter );
		if ( r.Dim ) { Paint.SetPen( Theme.Text.WithAlpha( 0.3f ) ); Paint.DrawText( rect.Shrink( 4, 0 ), r.Kind, TextFlag.RightCenter ); }
	}

	void Show( Row r )
	{
		picture.Visible = r.Sort == Sort.Textures; video.Visible = r.Sort == Sort.Videos; stage.Visible = !picture.Visible && !video.Visible; if ( !video.Visible && video.Video is not null ) video.Close(); shown = r; title.Text = r.Short; note.Text = notes.GetValueOrDefault( Key( r ), "" ); clip = null; if ( sound.IsValid() ) sound.Stop();
		var lines = r.Name == r.Short ? "" : r.Name; void Say( string t ) { if ( !string.IsNullOrEmpty( t ) ) lines += (lines.Length > 0 ? "\n" : "") + t; }
		try
		{
			switch ( r.Sort )
			{
				case Sort.Animations:
				{
					var body = CatalystAssets.Wears( character ); if ( body.Count == 0 ) { Say( "that character has no body of its own" ); stage.Empty(); break; }
					clip = r.Dim ? null : animations.Read( r.Name, body[0], body );
					if ( clip is null ) { Say( r.Dim ? "Its data lies in another package, one of a mission." : "It does not fit this character." ); stage.Empty(); break; }
					stage.Show( CatalystAssets.Skinned( body[0], clip ), body.Skip( 1 ).Select( m => CatalystAssets.Skinned( m, follows: true ) ).ToList(), clip, ( part, i ) => CatalystAssets.Dress( part, character, body[i] ) ); stage.Playing = true;
					part.Clear(); part.AddItem( "the whole clip", null, () => stage.Part( 0, 0, 1 ) );
					foreach ( var p in animations.Parts( r.Name, clip.FrameRate ) ) part.AddItem( $"{p.Sequence}  {p.From:0.00}-{p.To:0.00} s{(p.Scale != 1 ? $", x{p.Scale:0.##}" : "")}{(p.Loops ? ", loops" : "")}", p.Loops ? "repeat" : null, () => stage.Part( p.From, p.To, p.Scale ) );
					part.CurrentIndex = 0;
					Say( $"{clip.Duration:0.00} s, {clip.Frames} frames at {clip.FrameRate:0}" + (clip.Speed > 0.05f ? $", travels at {clip.Speed:0.0} m/s" : "") + (MathF.Abs( clip.Turns ) > 3 ? $", turns {MathF.Abs( clip.Turns ):0} degrees to the {(clip.Turns > 0 ? "left" : "right")}" : "") );
					break;
				}
				case Sort.Characters:
				{
					var body = CatalystAssets.Wears( r.Name ); if ( body.Count == 0 ) { Say( "no body of its own" ); stage.Empty(); break; }
					stage.Show( CatalystAssets.Skinned( body[0] ), body.Skip( 1 ).Select( m => CatalystAssets.Skinned( m ) ).ToList(), null, ( part, i ) => CatalystAssets.Dress( part, r.Name, body[i] ) ); Say( string.Join( "\n", body ) ); Say( CatalystAssets.SkeletonOf( body[0] ) );
					break;
				}
				case Sort.Models: stage.Show( CatalystAssets.Model( r.Name ), [], null ); Say( CatalystAssets.Describe( r.Name ) ); break;
				case Sort.Textures: stage.Empty(); picture.Show( CatalystAssets.Texture( r.Name ) ); Say( CatalystAssets.Describe( r.Name ) ); break;
				case Sort.Videos: stage.Empty(); voiced = null; clock.Text = ""; scrub.Value = 0; video.Open( r.Name ); break;
				case Sort.Sounds:
				{
					stage.Empty(); var s = CatalystAssets.Sound( r.Name ); Say( $"{s?.Sounds?.Count ?? 0} variations, one at random each time; double-click for another" );
					if ( s is { Sounds.Count: > 0 } ) { s.UI = true; sound = Sound.Play( s ); }
					break;
				}
			}
		}
		catch ( Exception ex ) { Say( ex.Message ); stage.Empty(); }
		about.Text = lines; Bar();
	}

	void Buttons() { bool runs = Films ? video.Playing : stage.Playing; play.Text = runs ? "Pause" : "Play"; play.Icon = runs ? "pause" : "play_arrow"; }

	// ---- notes ----

	readonly Dictionary<string, string> notes = new();
	static string Key( Row r ) => r.Sort + "\t" + r.Name;
	static string NotesFile => Project.Current is { } p ? Path.Combine( p.GetRootPath(), "catalyst_notes.txt" ) : null;

	void ReadNotes()
	{
		notes.Clear(); if ( NotesFile is not { } file || !File.Exists( file ) ) return;
		foreach ( var line in File.ReadAllLines( file ) ) if ( line.Split( '\t' ) is { Length: >= 3 } p ) notes[p[0] + "\t" + p[1]] = string.Join( ' ', p.Skip( 2 ) );
	}

	void SaveNote()
	{
		if ( shown is null || NotesFile is not { } file ) return; var text = note.Text.Replace( '\t', ' ' ).Trim();
		ReadNotes(); if ( text.Length == 0 ) notes.Remove( Key( shown ) ); else notes[Key( shown )] = text;
		File.WriteAllLines( file, notes.OrderBy( n => n.Key ).Select( n => n.Key + "\t" + n.Value ) ); list.Update();
	}
}

/// <summary>Where the asset window shows things: drag turns, the wheel comes closer, a drag with the right button moves.</summary>
sealed class AssetStage : SceneRenderingWidget
{
	public Action<string> Failed; public bool Playing = true, Travels; public float Rate = 1;
	float from, to, pace = 1;
	/// <summary>Only from one second to another, at some speed; all of it when both are 0.</summary>
	public void Part( float first, float last, float speed ) { from = first; to = last; pace = speed; time = first; Playing = true; }

	/// <summary>How far into the clip, 0 to 1.</summary>
	public float Share { get => clip is null ? 0 : time / MathF.Max( clip.Duration, 0.01f ); set { if ( clip is not null ) time = value * clip.Duration; } }

	readonly GameObject root; SkinnedModelRenderer body; CatalystAssets.Clip clip; float time, far = 120; Angles view = new( 12, 205, 0 ); Vector3 middle; Vector2 last;

	public AssetStage( Widget parent ) : base( parent )
	{
		MouseTracking = true; FocusMode = FocusMode.Click; MinimumHeight = 200; Scene = Scene.CreateEditorScene();
		using ( Scene.Push() )
		{
			Camera = new GameObject( true, "camera" ).AddComponent<CameraComponent>(); Camera.ZNear = 1; Camera.ZFar = 60000; Camera.FieldOfView = 45; Camera.BackgroundColor = new Color( 0.16f, 0.17f, 0.19f ); Camera.EnablePostProcessing = false;
			var sun = new GameObject( true, "sun" ) { WorldRotation = Rotation.From( 45, 160, 0 ) }.AddComponent<DirectionalLight>(); sun.LightColor = Color.White * 2.2f; sun.SkyColor = new Color( 0.45f, 0.48f, 0.55f ); sun.Shadows = false;
			root = new GameObject( true, "shown" );
			// the shaders are the city's, which count its light in their own unit
			SceneValues.Set( Scene, "MeEmissiveExposureScale", 0.0262f ); SceneValues.Set( Scene, "CatalystUnit", 0.0262f ); SceneValues.Set( Scene, "CatalystUsualExposure", 1f );
		}
	}

	public override void OnDestroyed() { base.OnDestroyed(); Scene?.Destroy(); Scene = null; }

	public void Empty() { clip = null; body = null; using ( Scene.Push() ) foreach ( var c in root.Children.ToList() ) c.Destroy(); Update(); }

	public void Show( Model first, IReadOnlyList<Model> others, CatalystAssets.Clip plays, Action<ModelRenderer, int> dress = null )
	{
		var same = body.IsValid() && plays is not null; Empty(); if ( first is null || first.IsError ) { Failed?.Invoke( "the model could not be made" ); return; }
		clip = plays; time = from = to = 0; pace = 1; var size = first.Bounds;
		using ( Scene.Push() )
		{
			var go = new GameObject( root, true, "first" );
			if ( first.BoneCount > 1 ) { body = go.AddComponent<SkinnedModelRenderer>(); body.UseAnimGraph = false; body.Model = first; if ( plays is not null ) { body.Sequence.Name = plays.Name; body.PlaybackRate = 0; } }
			else go.AddComponent<ModelRenderer>().Model = first;
			dress?.Invoke( go.GetComponent<ModelRenderer>(), 0 ); int part = 0;
			foreach ( var m in others ) if ( ++part > 0 && m is { IsError: false } ) { var r = new GameObject( root, true, "more" ).AddComponent<SkinnedModelRenderer>(); r.UseAnimGraph = false; r.Model = m; r.BoneMergeTarget = body; dress?.Invoke( r, part ); size = size.AddBBox( m.Bounds ); }
			Scene.GetSystem<FrostbiteCloth>()?.Add( go.GetComponent<ModelRenderer>() );
		}
		if ( same ) return;          // the next clip on the same character: stay where the viewer was
		middle = size.Center; far = MathF.Max( size.Size.Length * 1.1f, 15 );
	}

	protected override void PreFrame()
	{
		if ( Scene is null ) return;
		if ( clip is not null && body.IsValid() )
		{
			if ( Playing ) { float end = to > from ? MathF.Min( to, clip.Duration ) : clip.Duration; time += RealTime.Delta * Rate * pace; if ( time > end ) time = from + (time - end) % MathF.Max( end - from, 0.01f ); }
			if ( body.SceneModel.IsValid() ) body.Sequence.Time = time;
			root.WorldTransform = Travels ? clip.At( time ) : Transform.Zero;
		}
		Scene.EditorTick( RealTime.Now, RealTime.Delta ); CatalystAssets.Tick( Scene );
		var turned = view.ToRotation(); var at = middle + (Travels ? root.WorldPosition : default);
		Camera.WorldRotation = turned; Camera.WorldPosition = at - turned.Forward * far;
		if ( clip is not null ) using ( GizmoInstance.Push() ) { Gizmo.Draw.Color = Color.White.WithAlpha( 0.15f ); Gizmo.Draw.Grid( Gizmo.GridAxis.XY, 37.5f ); }
	}

	protected override void OnMousePress( MouseEvent e ) { base.OnMousePress( e ); last = e.LocalPosition; }
	protected override void OnMouseMove( MouseEvent e )
	{
		base.OnMouseMove( e ); var by = e.LocalPosition - last; last = e.LocalPosition;
		if ( e.ButtonState.HasFlag( MouseButtons.Left ) ) { view.yaw -= by.x * 0.4f; view.pitch = Math.Clamp( view.pitch + by.y * 0.4f, -89, 89 ); }
		else if ( e.ButtonState.HasFlag( MouseButtons.Right ) || e.ButtonState.HasFlag( MouseButtons.Middle ) ) { var r = view.ToRotation(); middle += (r.Left * by.x + r.Up * by.y) * far * 0.0015f; }
	}
	protected override void OnMouseWheel( WheelEvent e ) { base.OnMouseWheel( e ); far = Math.Clamp( far * (e.Delta > 0 ? 0.88f : 1.14f), 5, 50000 ); e.Accept(); }
}

/// <summary>A texture, as large as fits; the wheel makes it larger, a drag moves it about.</summary>
class PictureBox : Widget
{
	Texture texture; Pixmap pixels; float zoom = 1; Vector2 off, last; string trouble;
	public PictureBox( Widget parent ) : base( parent ) { MouseTracking = true; MinimumHeight = 200; }

	public void Show( Texture t )
	{
		texture = t; pixels = null; zoom = 1; off = 0; trouble = t is null ? "cannot be read" : null;
		if ( t is not null ) try { pixels = Pixmap.FromTexture( t ); } catch ( Exception ex ) { trouble = ex.Message; }
		Update();
	}

	/// <summary>A picture that is there already, where the viewer has moved the last one; or why there is none.</summary>
	protected void Show( Pixmap p, string why ) { texture = null; pixels = p; trouble = why; Update(); }
	/// <summary>As large as fits again.</summary>
	protected void Zoom() { zoom = 1; off = 0; }

	protected override void OnPaint()
	{
		Paint.ClearPen(); Paint.SetBrush( Theme.ControlBackground ); Paint.DrawRect( LocalRect );
		if ( pixels is null ) { Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) ); Paint.DrawText( LocalRect, trouble ?? "", TextFlag.Center ); return; }
		float scale = MathF.Min( MathF.Min( Width / pixels.Width, Height / pixels.Height ), 4 ) * zoom; var size = new Vector2( pixels.Width, pixels.Height ) * scale; Paint.Draw( new Rect( (Size - size) / 2 + off, size ), pixels );
	}

	protected override void OnMousePress( MouseEvent e ) { base.OnMousePress( e ); last = e.LocalPosition; }
	protected override void OnMouseMove( MouseEvent e ) { base.OnMouseMove( e ); if ( e.ButtonState.HasFlag( MouseButtons.Left ) ) { off += e.LocalPosition - last; Update(); } last = e.LocalPosition; }
	protected override void OnMouseWheel( WheelEvent e ) { base.OnMouseWheel( e ); zoom = Math.Clamp( zoom * (e.Delta > 0 ? 1.15f : 0.87f), 0.2f, 40 ); Update(); e.Accept(); }
}
