using System.Drawing;
using System.Windows.Forms;

namespace ClubMusic;

static class Look
{
	public static readonly Color Back = Color.FromArgb( 22, 22, 28 ), Panel = Color.FromArgb( 30, 30, 38 ), Line = Color.FromArgb( 48, 48, 58 ), Select = Color.FromArgb( 52, 60, 84 ), Hover = Color.FromArgb( 44, 44, 54 ),
		Text1 = Color.FromArgb( 232, 232, 238 ), Text2 = Color.FromArgb( 150, 150, 162 ), Dim = Color.FromArgb( 96, 96, 108 ), Accent = Color.FromArgb( 255, 196, 92 );

	public static Button Button( string text )
	{
		var b = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Panel, ForeColor = Text1, Margin = new Padding( 0, 0, 6, 0 ), Padding = new Padding( 6, 1, 6, 1 ), UseVisualStyleBackColor = false };
		(b.FlatAppearance.BorderColor, b.FlatAppearance.MouseOverBackColor, b.FlatAppearance.MouseDownBackColor) = (Line, Hover, Select);
		return b;
	}

	public static DataGridView Grid()
	{
		var g = new DataGridView
		{
			Dock = DockStyle.Fill, BackgroundColor = Panel, BorderStyle = BorderStyle.None, GridColor = Line, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
			RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false, MultiSelect = false,
			SelectionMode = DataGridViewSelectionMode.CellSelect, EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
			ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize, Margin = new Padding( 0 ),
		};
		(g.DefaultCellStyle.BackColor, g.DefaultCellStyle.ForeColor, g.DefaultCellStyle.SelectionBackColor, g.DefaultCellStyle.SelectionForeColor) = (Panel, Text1, Select, Text1);
		(g.ColumnHeadersDefaultCellStyle.BackColor, g.ColumnHeadersDefaultCellStyle.ForeColor, g.ColumnHeadersDefaultCellStyle.SelectionBackColor, g.ColumnHeadersDefaultCellStyle.SelectionForeColor) = (Back, Text2, Back, Text2);
		g.RowTemplate.Height = 24;
		// a tick box counts at once, not when the cell is left
		g.CurrentCellDirtyStateChanged += ( _, _ ) => { if ( g.IsCurrentCellDirty && g.CurrentCell is DataGridViewCheckBoxCell ) g.CommitEdit( DataGridViewDataErrorContexts.Commit ); };
		return g;
	}

	public static DataGridViewTextBoxColumn Text( string header, int width = 0, bool fill = false ) => new()
	{
		HeaderText = header, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, Width = width > 0 ? width : 100, AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
	};

	public static DataGridViewCheckBoxColumn Tick( string header ) => new() { HeaderText = header, Width = 46, FlatStyle = FlatStyle.Flat, SortMode = DataGridViewColumnSortMode.NotSortable };
}

/// <summary>
/// The tiny editor: the patch's sounds and effects with Off and Solo, and its fixed numbers, all changed live in this window's copy of it.
/// </summary>
sealed class PatchEditor : TableLayoutPanel
{
	readonly Button soundsTab = Look.Button( "Sounds" ), valuesTab = Look.Button( "Values" );
	readonly DataGridView sounds = Look.Grid(), values = Look.Grid();
	readonly TableLayoutPanel soundsPage = Page(), valuesPage = Page();
	readonly TextBox search = new() { PlaceholderText = "Search nodes and values", Dock = DockStyle.Fill, BackColor = Look.Panel, ForeColor = Look.Text1, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding( 0, 0, 0, 6 ) };
	readonly Label said = new() { AutoSize = true, ForeColor = Look.Text2, Anchor = AnchorStyles.Left, Margin = new Padding( 6, 6, 0, 0 ) };
	ClubSound club; PatchEdits edits; bool filling;

	public int Changes => edits?.Count ?? 0;

	public PatchEditor()
	{
		(ColumnCount, RowCount, Margin, Padding, Enabled) = (1, 3, new Padding( 0, 10, 0, 0 ), new Padding( 0 ), false);
		ColumnStyles.Add( new ColumnStyle( SizeType.Percent, 100 ) );   // without it the column takes the grids' own width, wider than the window
		RowStyles.Add( new RowStyle( SizeType.AutoSize ) ); RowStyles.Add( new RowStyle( SizeType.Percent, 100 ) ); RowStyles.Add( new RowStyle( SizeType.AutoSize ) );

		var tabs = new FlowLayoutPanel { AutoSize = true, Margin = new Padding( 0, 0, 0, 6 ), WrapContents = false };
		tabs.Controls.AddRange( [soundsTab, valuesTab] );
		soundsTab.Click += ( _, _ ) => Turn( soundsPage ); valuesTab.Click += ( _, _ ) => Turn( valuesPage );
		Controls.Add( tabs, 0, 0 );

		// sounds: Off mutes a recording or tone, or bypasses an effect
		sounds.Columns.AddRange( Look.Text( "Voice", 50 ), Look.Text( "Node", 190 ), Look.Text( "Plays", fill: true ), Look.Tick( "Off" ), Look.Tick( "Solo" ) );
		soundsPage.Controls.Add( Hint( "Off mutes a recording or a tone, or bypasses an effect; Solo hears only the sounds ticked. The patch's logic runs on either way. A Gain bypassed no longer turns its voice down: it can get loud." ), 0, 0 );
		soundsPage.Controls.Add( sounds, 0, 2 );
		sounds.CellValueChanged += ( _, e ) => SoundChanged( e.RowIndex, e.ColumnIndex );

		// values: the fixed numbers
		var number = Look.Text( "Number", 90 ); (number.ReadOnly, number.ValueType, number.DefaultCellStyle.Format) = (false, typeof( float ), "0.######");
		var data = Look.Text( "Data", 90 ); (data.DefaultCellStyle.Format, data.DefaultCellStyle.ForeColor) = ("0.######", Look.Text2);
		values.Columns.AddRange( Look.Text( "Node", 220 ), Look.Text( "Value", fill: true ), number, data );
		valuesPage.Controls.Add( Hint( "The patch's fixed numbers: inputs no other node drives. Dimmed ones this player never reads. A few are read only when the track begins: Restart from the top." ), 0, 0 );
		valuesPage.Controls.Add( search, 0, 1 );
		valuesPage.Controls.Add( values, 0, 2 );
		values.CellValueChanged += ( _, e ) => NumberChanged( e.RowIndex, e.ColumnIndex );
		values.DataError += ( _, e ) => { e.ThrowException = false; e.Cancel = true; Say( "Not a number: type one, or Esc to leave it." ); };
		search.TextChanged += ( _, _ ) => Filter();

		var pages = new Panel { Dock = DockStyle.Fill, Margin = new Padding( 0 ) };
		pages.Controls.AddRange( [soundsPage, valuesPage] );
		Controls.Add( pages, 0, 1 );

		var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding( 0, 8, 0, 0 ), WrapContents = true };
		var restart = Look.Button( "Restart from the top" ); var reset = Look.Button( "Reset all" ); var save = Look.Button( "Save changes…" ); var load = Look.Button( "Load changes…" );
		bar.Controls.AddRange( [restart, reset, save, load, said] );
		restart.Click += ( _, _ ) => { club.Restart(); Say( "From the top." ); };
		reset.Click += ( _, _ ) => { edits.Clear(); Fill(); Send(); Say( "Back to the patch as the data has it." ); };
		save.Click += ( _, _ ) => Save(); load.Click += ( _, _ ) => Load();
		Controls.Add( bar, 0, 2 );

		Turn( soundsPage );
	}

	static TableLayoutPanel Page()
	{
		var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding( 0 ), Padding = new Padding( 0 ) };
		p.ColumnStyles.Add( new ColumnStyle( SizeType.Percent, 100 ) );
		// its hint wraps at the page's width
		p.SizeChanged += ( _, _ ) => { foreach ( var hint in p.Controls.OfType<Label>() ) hint.MaximumSize = new Size( Math.Max( 100, p.ClientSize.Width ), 0 ); };
		p.RowStyles.Add( new RowStyle( SizeType.AutoSize ) ); p.RowStyles.Add( new RowStyle( SizeType.AutoSize ) ); p.RowStyles.Add( new RowStyle( SizeType.Percent, 100 ) );
		return p;
	}

	static Label Hint( string text ) => new() { Text = text, AutoSize = true, ForeColor = Look.Text2, Margin = new Padding( 0, 0, 0, 6 ) };

	void Turn( Control page )
	{
		soundsPage.Visible = page == soundsPage; valuesPage.Visible = page == valuesPage;
		foreach ( var (tab, on) in new[] { (soundsTab, page == soundsPage), (valuesTab, page == valuesPage) } ) (tab.BackColor, tab.ForeColor) = on ? (Look.Select, Look.Text1) : (Look.Panel, Look.Text2);
	}

	/// <summary>Takes the patch, once it is open.</summary>
	public void Attach( ClubSound club, PatchEdits edits )
	{
		(this.club, this.edits) = (club, edits);
		sounds.SuspendLayout(); values.SuspendLayout();
		foreach ( var u in edits.Units )
		{
			var row = sounds.Rows[sounds.Rows.Add( u.Voice, u.Node, u.Plays, false, false )]; row.Tag = u;
			if ( !u.Makes ) row.Cells[4] = new DataGridViewTextBoxCell { Value = "" };   // effects are not soloed
			row.Cells[4].ReadOnly = !u.Makes;
		}
		foreach ( var n in edits.Numbers )
		{
			var row = values.Rows[values.Rows.Add( n.Node, n.Name, n.Original, n.Original )]; row.Tag = n;
			if ( !n.Read ) row.DefaultCellStyle.ForeColor = Look.Dim;
		}
		sounds.ResumeLayout(); values.ResumeLayout();
		foreach ( var g in new[] { sounds, values } ) { g.ClearSelection(); g.CurrentCell = null; }
		Enabled = true; Fill();
		Say( $"{edits.Units.Count( u => u.Makes )} sounds, {edits.Units.Count( u => !u.Makes )} effects, {edits.Numbers.Count} numbers ({edits.Numbers.Count( n => !n.Read )} never read)." );
	}

	void SoundChanged( int r, int c )
	{
		if ( filling || r < 0 || c < 3 || sounds.Rows[r].Tag is not PatchEdits.Unit u ) return;
		bool on = sounds.Rows[r].Cells[c].Value is true; var set = c == 3 ? edits.Off : edits.Solo;
		if ( on ) set.Add( u.Key ); else set.Remove( u.Key );
		Shade(); Send();
	}

	void NumberChanged( int r, int c )
	{
		if ( filling || r < 0 || c != 2 || values.Rows[r].Tag is not PatchEdits.Number n ) return;
		var cell = values.Rows[r].Cells[2];
		if ( cell.Value is not float v || !float.IsFinite( v ) ) { filling = true; cell.Value = edits.Values.GetValueOrDefault( n.Key, n.Original ); filling = false; return; }
		edits.Set( n, v ); Mark( values.Rows[r], n ); Send();
		Say( v == n.Original ? $"{n.Name}: back to the data's {n.Original:0.######}." : $"{n.Name}: {n.Original:0.######} → {v:0.######}" );
	}

	/// <summary>The rows as the changes stand.</summary>
	void Fill()
	{
		filling = true;
		foreach ( DataGridViewRow row in sounds.Rows ) if ( row.Tag is PatchEdits.Unit u ) { row.Cells[3].Value = edits.Off.Contains( u.Key ); if ( u.Makes ) row.Cells[4].Value = edits.Solo.Contains( u.Key ); }
		foreach ( DataGridViewRow row in values.Rows ) if ( row.Tag is PatchEdits.Number n ) { row.Cells[2].Value = edits.Values.GetValueOrDefault( n.Key, n.Original ); Mark( row, n ); }
		filling = false; Shade();
	}

	void Mark( DataGridViewRow row, PatchEdits.Number n ) => row.Cells[2].Style.ForeColor = edits.Values.ContainsKey( n.Key ) ? Look.Accent : Color.Empty;

	/// <summary>What is not heard is dimmed: muted, bypassed, or left out by a solo.</summary>
	void Shade() { foreach ( DataGridViewRow row in sounds.Rows ) if ( row.Tag is PatchEdits.Unit u ) row.DefaultCellStyle.ForeColor = edits.Silent( u ) ? Look.Dim : Color.Empty; }

	void Filter()
	{
		var s = search.Text.Trim(); values.CurrentCell = null;
		foreach ( DataGridViewRow row in values.Rows )
			row.Visible = s.Length == 0 || row.Tag is PatchEdits.Number n && (n.Node.Contains( s, StringComparison.OrdinalIgnoreCase ) || n.Name.Contains( s, StringComparison.OrdinalIgnoreCase ));
	}

	void Send() => club.Do( edits.Snapshot() );

	void Say( string text ) => said.Text = text;

	void Save()
	{
		using var d = new SaveFileDialog { Filter = "Club changes (*.json)|*.json", FileName = "club changes.json", InitialDirectory = Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ) };
		if ( d.ShowDialog( this ) != DialogResult.OK ) return;
		try { edits.Save( d.FileName ); Say( $"Saved {edits.Count} changes to {Path.GetFileName( d.FileName )}." ); }
		catch ( Exception x ) { Say( "Could not save: " + x.Message ); }
	}

	void Load()
	{
		using var d = new OpenFileDialog { Filter = "Club changes (*.json)|*.json", InitialDirectory = Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ) };
		if ( d.ShowDialog( this ) != DialogResult.OK ) return;
		try { int unknown = edits.Load( d.FileName ); Fill(); Send(); Say( $"Loaded {edits.Count} changes" + (unknown > 0 ? $"; {unknown} did not match this patch." : ".") ); }
		catch ( Exception x ) { Say( "Could not load: " + x.Message ); }
	}
}
