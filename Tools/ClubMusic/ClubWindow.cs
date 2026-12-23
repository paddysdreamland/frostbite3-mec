using System.Drawing;
using System.Windows.Forms;
using NAudio.Wave;

namespace ClubMusic;

/// <summary>
/// Plays the club while it is open. The light flashes with the patch's own LightIntensity, the beat the club's spots take. Below, the
/// tiny editor (<see cref="PatchEditor"/>) changes this window's copy of the patch while it plays.
/// </summary>
sealed class ClubWindow : Form
{
	static readonly Color Back = Look.Back, Text1 = Look.Text1, Text2 = Look.Text2, Dark = Color.FromArgb( 34, 34, 42 ), Lit = Color.FromArgb( 240, 240, 250 );

	readonly Label status = new(), volumeValue = new(), distanceValue = new();
	readonly TrackBar volume = new(), distance = new();
	readonly LightPanel light = new();
	readonly PatchEditor editor = new() { Dock = DockStyle.Fill };
	readonly System.Windows.Forms.Timer tick = new() { Interval = 15 };
	ClubSound club; ClubStream stream; WaveOutEvent output; string loading = "Starting…";

	public ClubWindow()
	{
		Text = "Club music"; BackColor = Back; ForeColor = Text1; Font = new Font( "Segoe UI", 9.5f );
		AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF( 96, 96 ); ClientSize = new Size( 600, 760 ); MinimumSize = new Size( 500, 560 );
		StartPosition = FormStartPosition.CenterScreen;

		var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding( 16, 12, 16, 10 ), ColumnCount = 3, RowCount = 7 };
		grid.ColumnStyles.Add( new ColumnStyle( SizeType.AutoSize ) ); grid.ColumnStyles.Add( new ColumnStyle( SizeType.Percent, 100 ) ); grid.ColumnStyles.Add( new ColumnStyle( SizeType.Absolute, 56 ) );
		foreach ( var _ in Enumerable.Range( 0, 2 ) ) grid.RowStyles.Add( new RowStyle( SizeType.AutoSize ) );
		grid.RowStyles.Add( new RowStyle( SizeType.Absolute, 56 ) );
		foreach ( var _ in Enumerable.Range( 0, 3 ) ) grid.RowStyles.Add( new RowStyle( SizeType.AutoSize ) );
		grid.RowStyles.Add( new RowStyle( SizeType.Percent, 100 ) );

		var title = new Label { Text = "Downtown club", AutoSize = true, Font = new Font( "Segoe UI Semibold", 14f ), Margin = new Padding( 0 ) };
		var sub = new Label { Text = $"{ClubSound.Patch}, made live by the mount's sound code", AutoSize = true, ForeColor = Text2, Margin = new Padding( 1, 0, 0, 8 ) };
		grid.Controls.Add( title, 0, 0 ); grid.SetColumnSpan( title, 3 );
		grid.Controls.Add( sub, 0, 1 ); grid.SetColumnSpan( sub, 3 );
		light.Dock = DockStyle.Fill; light.Margin = new Padding( 0, 0, 0, 10 ); light.BackColor = Dark;
		grid.Controls.Add( light, 0, 2 ); grid.SetColumnSpan( light, 3 );

		Slider( grid, 3, "Volume", volume, volumeValue, 0, 100, 70 );
		Slider( grid, 4, "Distance", distance, distanceValue, 1, 100, 8 );
		volume.ValueChanged += ( _, _ ) => Apply();
		distance.ValueChanged += ( _, _ ) => Apply();

		status.AutoSize = true; status.ForeColor = Text2; status.Margin = new Padding( 1, 6, 0, 0 );
		grid.Controls.Add( status, 0, 5 ); grid.SetColumnSpan( status, 3 );
		grid.Controls.Add( editor, 0, 6 ); grid.SetColumnSpan( editor, 3 );
		Controls.Add( grid );

		tick.Tick += ( _, _ ) => Tick();
		Apply();
	}

	static void Slider( TableLayoutPanel grid, int row, string name, TrackBar bar, Label value, int min, int max, int at )
	{
		grid.Controls.Add( new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding( 0, 0, 10, 0 ) }, 0, row );
		(bar.Minimum, bar.Maximum, bar.Value, bar.TickStyle, bar.Dock, bar.BackColor, bar.AutoSize) = (min, max, at, TickStyle.None, DockStyle.Fill, Back, false);
		bar.Height = 30; bar.SmallChange = 1; bar.LargeChange = 10;
		grid.Controls.Add( bar, 1, row );
		value.AutoSize = true; value.Anchor = AnchorStyles.Right; value.ForeColor = Text2;
		grid.Controls.Add( value, 2, row );
	}

	void Apply()
	{
		volumeValue.Text = $"{volume.Value} %"; distanceValue.Text = $"{distance.Value} m";
		// 100 %: half the mount's level, the most sixteen bits hold at any distance (the patch is made at half and the mount plays it at
		// twice). Squared, so the slider's lower half stays useful.
		if ( stream is not null ) stream.Volume = 0.5f * MathF.Pow( volume.Value / 100f, 2 );
		if ( club is not null ) club.Distance = distance.Value;
	}

	[System.Runtime.InteropServices.DllImport( "dwmapi.dll" )] static extern int DwmSetWindowAttribute( IntPtr window, int attribute, ref int value, int size );
	protected override void OnHandleCreated( EventArgs e ) { base.OnHandleCreated( e ); int dark = 1; DwmSetWindowAttribute( Handle, 20, ref dark, sizeof( int ) ); }   // a dark title bar

	protected override void OnShown( EventArgs e )
	{
		base.OnShown( e ); tick.Start();
		Task.Run( () =>
		{
			try
			{
				var game = ClubSound.FindGame() ?? throw new InvalidOperationException( "Mirror's Edge Catalyst was not found. Set FROSTBITE_GAME to its folder." );
				var opened = ClubSound.Open( game, s => loading = s );
				BeginInvoke( () => Play( opened ) );
			}
			catch ( Exception x ) { loading = "Could not start: " + x.Message; }
		} );
	}

	void Play( ClubSound opened )
	{
		if ( IsDisposed ) return;
		club = opened; stream = new ClubStream( club ); Apply();
		editor.Attach( club, new PatchEdits( club.Graph, club.Name ) );   // before the sound's thread begins: it reads the patch as the data has it
		output = new WaveOutEvent { DesiredLatency = 240, NumberOfBuffers = 4 };
		output.Init( stream ); output.Play(); loading = null;
	}

	void Tick()
	{
		if ( output is null ) { status.Text = loading; return; }
		long heard = output.GetPosition() / stream.WaveFormat.BlockAlign / ClubSound.Step;
		light.Level = Math.Clamp( club.LightAt( heard ) / 50f, 0, 1 );
		var t = TimeSpan.FromSeconds( heard / 100.0 );
		status.Text = output.PlaybackState == PlaybackState.Playing ? $"Playing  {(int)t.TotalMinutes:00}:{t.Seconds:00}" + (editor.Changes > 0 ? $"   ·   {editor.Changes} change{(editor.Changes == 1 ? "" : "s")}" : "") : $"Stopped ({output.PlaybackState})";
	}

	protected override void OnFormClosed( FormClosedEventArgs e )
	{
		tick.Stop(); output?.Stop(); output?.Dispose(); base.OnFormClosed( e );
	}

	/// <summary>The club's light, as bright as the patch says.</summary>
	sealed class LightPanel : Panel
	{
		float level;
		public LightPanel() { DoubleBuffered = true; ResizeRedraw = true; }
		[System.ComponentModel.DesignerSerializationVisibility( System.ComponentModel.DesignerSerializationVisibility.Hidden )]
		public float Level { get => level; set { if ( MathF.Abs( value - level ) < 0.004f ) return; level = value; Invalidate(); } }
		protected override void OnPaint( PaintEventArgs e )
		{
			int Mix( int a, int b ) => (int)(a + (b - a) * level);
			using var fill = new SolidBrush( Color.FromArgb( Mix( Dark.R, Lit.R ), Mix( Dark.G, Lit.G ), Mix( Dark.B, Lit.B ) ) );
			e.Graphics.FillRectangle( fill, ClientRectangle );
		}
	}
}
