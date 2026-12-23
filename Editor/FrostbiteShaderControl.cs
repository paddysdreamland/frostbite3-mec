using System;
using Editor;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The shader picker of a Frostbite Material (FrostbiteMaterial.Shader, [Editor( "frostbite_shader" )]): the mounted game's shaders in a list
/// one can also type into (the list narrows as one types). Its parameters show under it once the shader is lifted on this machine.
/// </summary>
[CustomEditor( typeof( string ), NamedEditor = "frostbite_shader" )]
public class FrostbiteShaderControlWidget : ControlWidget
{
	readonly ComboBox combo;

	public override bool IsControlActive => combo.IsValid() && combo.LineEdit.IsValid() && combo.LineEdit.IsFocused;

	public FrostbiteShaderControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Row();
		combo = new ComboBox( this ) { Editable = true };
		if ( GameMount.Mounted is GameMount host ) foreach ( var s in host.ShaderAssets ) combo.AddItem( s );
		combo.CurrentText = property.As.String ?? "";
		combo.TextChanged += delegate { SerializedProperty.SetValue( combo.CurrentText ); };
		Layout.Add( combo );
	}

	protected override void OnValueChanged()
	{
		base.OnValueChanged();
		if ( combo.IsValid() && (!combo.LineEdit.IsValid() || !combo.LineEdit.IsFocused) ) combo.CurrentText = SerializedProperty.As.String ?? "";
	}

	protected override void OnPaint() { }
}
