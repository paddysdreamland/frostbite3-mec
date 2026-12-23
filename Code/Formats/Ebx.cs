using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// One EBX instance or struct value. Fields are keyed by their Frostbite name. Values are bool,
/// sbyte/byte/short/ushort/int/uint/long/ulong, float/double, string, Guid, Sha1, List&lt;object&gt;
/// for arrays, EbxObject for structs, EbxPointer for pointers, EbxResourceRef for resource ids
/// and EbxEnum for enums.
/// </summary>
public class EbxObject
{
	public string Type;
	public Guid InstanceGuid;      // only for exported instances
	public int Index = -1;         // position in the partition, -1 for structs
	public string[] Kinds;         // its type and the types that one is a kind of, nearest first; not for structs
	public readonly Dictionary<string, object> Fields = new( StringComparer.OrdinalIgnoreCase );

	public object this[string name] => Fields.TryGetValue( name, out var v ) ? v : null;

	public T Get<T>( string name, T fallback = default ) => Fields.TryGetValue( name, out var v ) && v is T t ? t : fallback;
	public List<object> List( string name ) => Get<List<object>>( name ) ?? new List<object>();

	public override string ToString() => Index >= 0 ? $"{Type} #{Index}" : Type;
}

public enum EbxPointerKind : byte { Null, Internal, External }

public readonly record struct EbxPointer( EbxPointerKind Kind, int Index, Guid FileGuid, Guid InstanceGuid )
{
	public override string ToString() => Kind switch
	{
		EbxPointerKind.Internal => $"-> #{Index}",
		EbxPointerKind.External => $"-> {FileGuid}/{InstanceGuid}",
		_ => "null",
	};
}

public readonly record struct EbxResourceRef( ulong ResRid )
{
	public override string ToString() => $"res 0x{ResRid:X16}";
}

public readonly record struct EbxEnum( string Type, int Value, string Name )
{
	public override string ToString() => Name ?? Value.ToString();
}

/// <summary>A parsed EBX partition: every instance, plus the imports external pointers index.</summary>
public class EbxPartition
{
	public Guid FileGuid;
	public readonly List<EbxObject> Objects = new();
	public readonly List<(Guid FileGuid, Guid InstanceGuid)> Imports = new();

	public EbxObject Root => Objects.Count > 0 ? Objects[0] : null;

	public EbxObject Resolve( object pointer )
		=> pointer is EbxPointer { Kind: EbxPointerKind.Internal } p && p.Index < Objects.Count ? Objects[p.Index] : null;
}

/// <summary>
/// Reader for the self-describing EBX used by Catalyst (magic 0x0FB2D1CE, Frosty "EbxVersion 2").
/// Every file carries its own type and field descriptors with names, so no generated SDK is needed:
/// the result is a generic object tree.
/// </summary>
public class EbxReader
{
	const uint MagicV2 = 0x0FB2D1CE;
	const uint MagicV4 = 0x0FB4D1CE;

	struct Field { public string Name; public int Type; public ushort ClassRef; public uint DataOffset; }
	struct Class { public string Name; public int FieldIndex; public int FieldCount; public int Alignment; public int Type; public int Size; }
	struct Instance { public ushort ClassRef; public ushort Count; public bool Exported; }
	struct ArrayInfo { public uint Offset; public uint Count; public int ClassRef; }

	// EbxFieldType, from (Type >> 4) & 0x1F
	const int T_Inherited = 0x00, T_Struct = 0x02, T_Pointer = 0x03, T_Array = 0x04, T_String = 0x06, T_CString = 0x07,
		T_Enum = 0x08, T_FileRef = 0x09, T_Boolean = 0x0A, T_Int8 = 0x0B, T_UInt8 = 0x0C, T_Int16 = 0x0D, T_UInt16 = 0x0E,
		T_Int32 = 0x0F, T_UInt32 = 0x10, T_UInt64 = 0x11, T_Int64 = 0x12, T_Float32 = 0x13, T_Float64 = 0x14, T_Guid = 0x15,
		T_Sha1 = 0x16, T_ResourceRef = 0x17, T_Function = 0x18, T_TypeRef = 0x19, T_BoxedValueRef = 0x1A, T_Delegate = 0x1C;

	readonly byte[] d;
	int pos;
	uint stringsOffset;
	long arraysOffset;
	readonly List<Field> fields = new();
	readonly List<Class> classes = new();
	readonly List<Instance> instances = new();
	readonly List<ArrayInfo> arrays = new();
	readonly EbxPartition partition = new();

	EbxReader( byte[] data ) => d = data;

	public static bool IsEbx( byte[] data ) => data.Length >= 4 && BitConverter.ToUInt32( data, 0 ) is MagicV2 or MagicV4;

	/// <summary>Parse only the header: partition guid and root type, without reading instances.</summary>
	public static (Guid FileGuid, string RootType) ReadHeader( byte[] data )
	{
		var r = new EbxReader( data );
		r.ReadDescriptors( stopAfterInstances: true );
		var root = r.instances.Count > 0 ? r.classes[r.instances[0].ClassRef].Name : null;
		return (r.partition.FileGuid, root);
	}

	public static EbxPartition Read( byte[] data )
	{
		var r = new EbxReader( data );
		r.ReadDescriptors();
		r.ReadInstances();
		return r.partition;
	}

	uint U32() { var v = BitConverter.ToUInt32( d, pos ); pos += 4; return v; }
	ushort U16() { var v = BitConverter.ToUInt16( d, pos ); pos += 2; return v; }
	Guid ReadGuid() { var g = new Guid( d.AsSpan( pos, 16 ) ); pos += 16; return g; }
	void Pad( int alignment ) { if ( alignment > 1 ) while ( pos % alignment != 0 ) pos++; }

	void ReadDescriptors( bool stopAfterInstances = false )
	{
		uint magic = U32();
		if ( magic != MagicV2 && magic != MagicV4 )
			throw new InvalidDataException( $"Not an EBX v2/v4 file (magic {magic:X8})" );

		stringsOffset = U32();
		U32(); // strings + data length
		uint guidCount = U32();
		ushort instanceCount = U16();
		ushort exportedCount = U16();
		U16(); // unique class count
		ushort classTypeCount = U16();
		ushort fieldTypeCount = U16();
		ushort typeNamesLen = U16();
		uint stringsLen = U32();
		uint arrayCount = U32();
		uint dataLen = U32();
		arraysOffset = stringsOffset + stringsLen + dataLen;
		partition.FileGuid = ReadGuid();

		if ( magic == MagicV4 )
		{
			U32(); U32(); // boxed values: Catalyst ships v2 only
		}
		else Pad( 16 );

		for ( int i = 0; i < guidCount; i++ )
			partition.Imports.Add( (ReadGuid(), ReadGuid()) );

		// Type and field names, keyed by Frostbite's string hash
		var names = new Dictionary<int, string>();
		int namesEnd = pos + typeNamesLen;
		while ( pos < namesEnd )
		{
			int start = pos;
			while ( d[pos] != 0 ) pos++;
			var name = Encoding.ASCII.GetString( d, start, pos - start );
			pos++;
			names.TryAdd( Hash( name ), name );
		}
		pos = namesEnd;

		for ( int i = 0; i < fieldTypeCount; i++ )
		{
			int hash = (int)U32();
			int type = U16();
			if ( magic == MagicV4 ) type >>= 1;
			fields.Add( new Field { Name = names[hash], Type = type, ClassRef = U16(), DataOffset = U32() } );
			U32(); // second offset
		}

		for ( int i = 0; i < classTypeCount; i++ )
		{
			int hash = (int)U32();
			var c = new Class { Name = names[hash], FieldIndex = (int)U32(), FieldCount = d[pos], Alignment = d[pos + 1] };
			pos += 2;
			c.Type = U16();
			if ( magic == MagicV4 ) c.Type >>= 1;
			c.Size = U16();
			U16(); // second size
			classes.Add( c );
		}

		for ( int i = 0; i < instanceCount; i++ )
			instances.Add( new Instance { ClassRef = U16(), Count = U16(), Exported = i < exportedCount } );
		if ( stopAfterInstances ) return;

		Pad( 16 );
		for ( int i = 0; i < arrayCount; i++ )
			arrays.Add( new ArrayInfo { Offset = U32(), Count = U32(), ClassRef = (int)U32() } );

		pos = (int)(stringsOffset + stringsLen);
	}

	void ReadInstances()
	{
		// Create every object first so internal pointers can name any index.
		int index = 0; var known = new Dictionary<ushort, string[]>();
		foreach ( var inst in instances )
		{
			if ( !known.TryGetValue( inst.ClassRef, out var kinds ) ) known[inst.ClassRef] = kinds = Lineage( inst.ClassRef );
			for ( int i = 0; i < inst.Count; i++ )
				partition.Objects.Add( new EbxObject { Type = kinds[0], Kinds = kinds, Index = index++ } );
		}

		index = 0;
		foreach ( var inst in instances )
		{
			var c = classes[inst.ClassRef];
			for ( int i = 0; i < inst.Count; i++ )
			{
				Pad( c.Alignment );
				var obj = partition.Objects[index++];
				if ( inst.Exported ) obj.InstanceGuid = ReadGuid();
				if ( c.Alignment != 4 ) pos += 8;
				ReadClass( c, obj );
			}
		}
	}

	static int Kind( int type ) => (type >> 4) & 0x1F;

	/// <summary>A type's name, and those of the types it is made from: the file says so with a field of its own.</summary>
	string[] Lineage( int at )
	{
		var names = new List<string>();
		while ( at >= 0 && names.Count < 32 )
		{
			var c = classes[at]; names.Add( c.Name ); at = -1;
			for ( int j = 0; j < c.FieldCount; j++ ) if ( Kind( fields[c.FieldIndex + j].Type ) == T_Inherited ) { at = fields[c.FieldIndex + j].ClassRef; break; }
		}
		return names.ToArray();
	}

	void ReadClass( Class c, EbxObject obj )
	{
		for ( int j = 0; j < c.FieldCount; j++ )
		{
			var f = fields[c.FieldIndex + j];
			int kind = Kind( f.Type );

			if ( kind == T_Inherited )
			{
				ReadClass( classes[f.ClassRef], obj );
				continue;
			}

			if ( kind is T_ResourceRef or T_TypeRef or T_FileRef or T_BoxedValueRef or T_UInt64 or T_Int64 or T_Float64 )
				Pad( 8 );
			else if ( kind is T_Array or T_Pointer )
				Pad( 4 );

			if ( kind == T_Array )
			{
				var arrayClass = classes[f.ClassRef];
				var element = fields[arrayClass.FieldIndex];
				var info = arrays[(int)U32()];
				int back = pos;
				pos = (int)(arraysOffset + info.Offset);
				var list = new List<object>( (int)info.Count );
				for ( int i = 0; i < info.Count; i++ )
					list.Add( ReadField( Kind( element.Type ), element.ClassRef ) );
				pos = back;
				obj.Fields[f.Name] = list;
			}
			else
			{
				obj.Fields[f.Name] = ReadField( kind, f.ClassRef );
			}
		}
		Pad( c.Alignment );
	}

	object ReadField( int kind, ushort classRef )
	{
		switch ( kind )
		{
			case T_Boolean: return d[pos++] != 0;
			case T_Int8: return (sbyte)d[pos++];
			case T_UInt8: return d[pos++];
			case T_Int16: { var v = BitConverter.ToInt16( d, pos ); pos += 2; return v; }
			case T_UInt16: return U16();
			case T_Int32: { var v = BitConverter.ToInt32( d, pos ); pos += 4; return v; }
			case T_UInt32: return U32();
			case T_Int64: { var v = BitConverter.ToInt64( d, pos ); pos += 8; return v; }
			case T_UInt64: { var v = BitConverter.ToUInt64( d, pos ); pos += 8; return v; }
			case T_Float32: { var v = BitConverter.ToSingle( d, pos ); pos += 4; return v; }
			case T_Float64: { var v = BitConverter.ToDouble( d, pos ); pos += 8; return v; }
			case T_Guid: return ReadGuid();
			case T_Sha1: { var v = new Sha1( d.AsSpan( pos, 20 ) ); pos += 20; return v; }
			case T_ResourceRef: { var v = BitConverter.ToUInt64( d, pos ); pos += 8; return new EbxResourceRef( v ); }
			case T_String:
				{
					var s = Encoding.ASCII.GetString( d, pos, 32 );
					pos += 32;
					int nul = s.IndexOf( '\0' );
					return nul >= 0 ? s[..nul] : s;
				}
			case T_CString: return ReadString( U32() );
			case T_FileRef: { var s = ReadString( U32() ); pos += 4; return s; }
			case T_TypeRef:
			case T_Delegate: { var s = ReadString( U32() ); pos += 4; return s; }
			case T_BoxedValueRef: pos += 16; return null;
			case T_Struct:
				{
					var sc = classes[classRef];
					Pad( sc.Alignment );
					var obj = new EbxObject { Type = sc.Name };
					ReadClass( sc, obj );
					return obj;
				}
			case T_Enum:
				{
					int v = BitConverter.ToInt32( d, pos );
					pos += 4;
					var ec = classes[classRef];
					string name = null;
					for ( int i = 0; i < ec.FieldCount; i++ )
						if ( fields[ec.FieldIndex + i].DataOffset == (uint)v ) { name = fields[ec.FieldIndex + i].Name; break; }
					return new EbxEnum( ec.Name, v, name );
				}
			case T_Pointer:
				{
					uint index = U32();
					if ( (index >> 31) == 1 )
					{
						var import = partition.Imports[(int)(index & 0x7FFFFFFF)];
						return new EbxPointer( EbxPointerKind.External, -1, import.FileGuid, import.InstanceGuid );
					}
					return index == 0 ? new EbxPointer( EbxPointerKind.Null, -1, default, default ) : new EbxPointer( EbxPointerKind.Internal, (int)index - 1, default, default );
				}
			default:
				throw new InvalidDataException( $"EBX field type 0x{kind:X2} at {pos} is not readable" );
		}
	}

	string ReadString( uint offset )
	{
		if ( offset == 0xFFFFFFFF ) return "";
		int p = (int)(stringsOffset + offset);
		int start = p;
		while ( d[p] != 0 ) p++;
		return Encoding.UTF8.GetString( d, start, p - start );
	}

	/// <summary>djb2 variant Frostbite uses for EBX type and field names (xor, not add).</summary>
	public static int Hash( string s )
	{
		int hash = 5381;
		foreach ( char ch in s ) hash = (hash * 33) ^ (byte)ch;
		return hash;
	}
}
