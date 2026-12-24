// node Tools/scenevalues.js [check]: gives the CatalystFog_* values in Assets/shaders/mec/fog_scene.slangh their places in the
// scene's value texture, from the list in Code/Base/Shaders/SceneValues.cs (the mount's own shaders are compiled with the
// project, so they cannot be told at run time as the game's are). Run it after a change to that list, then open the project once
// so that s&box compiles fog, sky and particle again. "check" writes nothing and fails where the two do not agree.
const fs = require( 'fs' ), path = require( 'path' ), root = path.join( __dirname, '..' );
const source = fs.readFileSync( path.join( root, 'Code/Base/Shaders/SceneValues.cs' ), 'utf8' );
const names = [ ...source.match( /string\[\] names =\s*\{([\s\S]*?)\};/ )[1].matchAll( /"(\w+)"/g ) ].map( m => m[1] );
const file = path.join( root, 'Assets/shaders/mec/fog_scene.slangh' ), was = fs.readFileSync( file, 'utf8' );
const place = n => { const k = names.indexOf( n ); if ( k < 0 ) throw new Error( n + ' is not in SceneValues.names' ); return k; };
const now = was
	// a declaration as it was: float3 Name < Attribute( "Name" ); Default3( a, b, c ); >;
	.replace( /^float([34]?) (\w+) < Attribute\( "(\w+)" \); Default[34]?\( ([^)]*) \); >;/gm, ( _, n, own, name, d ) => {
		const four = d.split( ',' ).map( x => x.trim() ); while ( four.length < 4 ) four.push( '0' );
		return `#define ${own} FbSceneValue( ${place( name )}, float4( ${four.join( ', ' )} ) )${ { '': '.x', 3: '.xyz', 4: '' }[n] }`; } )
	// one that has its place already
	.replace( /^#define (CatalystFog_\w+) FbSceneValue\( \d+,/gm, ( _, own ) => `#define ${own} FbSceneValue( ${place( own )},` );
if ( /< Attribute\( "CatalystFog_/.test( now ) ) throw new Error( 'a value is still read from the scene itself' );
if ( process.argv[2] === 'check' ) { if ( now !== was ) { console.error( 'fog_scene.slangh does not agree with SceneValues.names: run node Tools/scenevalues.js' ); process.exit( 1 ); } console.log( 'fog_scene.slangh agrees with SceneValues.names' ); }
else { fs.writeFileSync( file, now ); console.log( ( now.match( /FbSceneValue\( \d+/g ) || [] ).length + ' values have their places' ); }
