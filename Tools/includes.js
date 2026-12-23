// the mount's own shader include files as text in its code, for the packaged mount
const fs=require("fs");process.chdir(__dirname);const A="../Assets/shaders/";
const names=["mec/fog_common.slang","mec/lightmap.slangh"];
let s=`namespace Frostbite3.Base;

/// <summary>
/// The include files a lifted shader asks for, word for word as they are in Assets/shaders. A mount that comes packaged with the game has its
/// files mounted for the menu, where its own code cannot read them; from a project in the editor the files themselves are used. Made from
/// those files by Tools/includes.js: change them there, not here.
/// </summary>
static class ShaderIncludes
{
	public static string Of( string name ) => name switch { ${names.map((n,i)=>`"${n}" => File${i}`).join(', ')}, _ => null };
`;
names.forEach((n,i)=>{const t=fs.readFileSync(A+n,'utf8').replace(/^\uFEFF/,'').replace(/\r\n/g,'\n').replace(/\n$/,'');let q='"""';while(t.includes(q))q+='"';s+=`\n	const string File${i} = ${q}\n${t}\n${q};\n`});
s+='}\n';fs.writeFileSync('../Code/Base/Shaders/ShaderIncludes.cs',s.replace(/\n/g,'\r\n'));
