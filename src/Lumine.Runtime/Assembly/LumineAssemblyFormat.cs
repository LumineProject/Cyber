using System.Text;

namespace Lumine;

/// <summary>
/// Versioned binary serializer for .lumlib and .lumexe files.
/// The format is intentionally simple in v1 so it can be inspected and rewritten easily.
/// </summary>
public static class LumineAssemblyFormat {
	private static readonly byte[] Magic = "LUMN"u8.ToArray();
	public const ushort FormatVersion = 1;
	public const ushort MinimumSupportedFormatVersion = 1;
	private const int MaxTableItems = 1_000_000;
	private const int MaxStringBytes = 16 * 1024 * 1024;

	public static void Write(string path, LumineAssembly assembly) {
		var fullPath = Path.GetFullPath(path);
		var directory = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

		using var stream = File.Create(fullPath);
		Write(stream, assembly);
	}

	public static void Write(Stream stream, LumineAssembly assembly) {
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(assembly);
		ValidateForWrite(assembly);
		LumineVerifier.Verify(assembly);

		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(FormatVersion);
		writer.Write((byte)assembly.Kind);
		writer.Write((byte)assembly.PointerSize);
		WriteString(writer, assembly.Name);
		WriteVersion(writer, assembly.Version);
		writer.Write(assembly.EntryFunction);
		writer.Write((byte)assembly.Abi.Endian);
		writer.Write(assembly.Abi.LayoutVersion);
		WriteString(writer, assembly.Abi.StringAbi);
		WriteString(writer, assembly.Abi.GcAbi);
		WriteString(writer, assembly.Abi.ErrorAbi);
		WriteString(writer, assembly.Abi.CallingConvention);
		writer.Write((ulong)assembly.RequiredCapabilities);

		writer.Write(assembly.References.Length);
		foreach (var reference in assembly.References) {
			WriteString(writer, reference.Name);
			WriteVersion(writer, reference.Version);
		}

		writer.Write(assembly.Constants.Length);
		foreach (var constant in assembly.Constants) {
			writer.Write((byte)constant.Type);
			writer.Write(constant.Bits);
		}

		writer.Write(assembly.Strings.Length);
		foreach (var value in assembly.Strings)
			WriteString(writer, value);

		writer.Write(assembly.HostImports.Length);
		foreach (var import in assembly.HostImports) {
			WriteString(writer, import.Name);
			WriteSignature(writer, import.ReturnType, import.ParameterTypes);
		}

		writer.Write(assembly.FunctionImports.Length);
		foreach (var import in assembly.FunctionImports) {
			WriteString(writer, import.AssemblyName);
			WriteString(writer, import.FunctionName);
			WriteSignature(writer, import.ReturnType, import.ParameterTypes);
		}

		writer.Write(assembly.Functions.Length);
		foreach (var function in assembly.Functions) {
			WriteString(writer, function.Name);
			writer.Write(function.IsExported);
			writer.Write((byte)function.ExecutionHint);
			WriteSignature(writer, function.ReturnType, function.ParameterTypes);

			writer.Write(function.RegisterTypes.Length);
			foreach (var type in function.RegisterTypes)
				writer.Write((byte)type);

			writer.Write(function.Code.Length);
			foreach (var instruction in function.Code) {
				writer.Write((byte)instruction.Op);
				writer.Write(instruction.A);
				writer.Write(instruction.B);
				writer.Write(instruction.C);
				writer.Write(instruction.D);
			}
		}

		writer.Write(assembly.Types.Length);
		foreach (var type in assembly.Types) {
			writer.Write(type.Id);
			WriteString(writer, type.Name);
			WriteString(writer, type.Kind);
			writer.Write(type.Size);
			writer.Write(type.BaseTypeId);
			writer.Write(type.IsManaged);
			WriteStrings(writer, type.Attributes ?? Array.Empty<string>());
			writer.Write(type.Members.Count);
			foreach (var member in type.Members) {
				writer.Write(member.Id);
				WriteString(writer, member.Name);
				WriteString(writer, member.Kind);
				WriteString(writer, member.Signature);
				writer.Write(member.IsPublic);
				writer.Write(member.Offset);
				WriteStrings(writer, member.Attributes ?? Array.Empty<string>());
			}
		}

		// Module-scoped storage, including raw storage descriptors.
		writer.Write(assembly.Globals.Length);
		foreach (var global in assembly.Globals) {
			WriteString(writer, global.Name);
			writer.Write((byte)global.InitialValue.Type);
			writer.Write(global.InitialValue.Bits);
			writer.Write(global.Mutable);
			// Fixed-size raw storage, used for C aggregates and inline arrays.
			writer.Write(global.StorageBytes);
			writer.Write(global.StorageAlignment);
			var data = global.InitialBytes ?? Array.Empty<byte>();
			writer.Write(data.Length);
			writer.Write(data);
		}

	}

	public static LumineAssembly Read(string path) {
		var fullPath = Path.GetFullPath(path);
		using var stream = File.OpenRead(fullPath);
		var assembly = Read(stream);
		assembly.Location = fullPath;
		return assembly;
	}

	public static LumineAssembly Read(Stream stream) {
		ArgumentNullException.ThrowIfNull(stream);
		try {
			using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
			var magic = reader.ReadBytes(Magic.Length);
			if (!magic.AsSpan().SequenceEqual(Magic))
				throw new LumineLoadException("Not a Lumine assembly: invalid LUMN header.");

			var formatVersion = reader.ReadUInt16();
			if (formatVersion < MinimumSupportedFormatVersion || formatVersion > FormatVersion)
				throw new LumineLoadException($"Unsupported Lumine assembly format {formatVersion}; runtime supports {MinimumSupportedFormatVersion}..{FormatVersion}.");

			var kind = ReadEnum<LumineAssemblyKind>(reader.ReadByte(), "assembly kind");
			var pointerSize = reader.ReadByte();
			if (pointerSize is not (4 or 8))
				throw new LumineLoadException($"Invalid pointer size {pointerSize}.");

			var name = ReadString(reader);
			var version = ReadVersion(reader);
			var entry = reader.ReadInt32();
			var endian = ReadEnum<LEndian>(reader.ReadByte(), "endianness");
			var layoutVersion = reader.ReadUInt16();
			var stringAbi = ReadString(reader);
			var gcAbi = ReadString(reader);
			var errorAbi = ReadString(reader);
			var callingConvention = ReadString(reader);
			var requiredCapabilities = (LumineCapability)reader.ReadUInt64();
			var abi = new LumineAbiDescriptor(pointerSize, endian, layoutVersion, stringAbi, gcAbi, errorAbi,
				callingConvention);

			var references = new LAssemblyReference[ReadCount(reader, "assembly references")];
			for (var i = 0; i < references.Length; i++)
				references[i] = new LAssemblyReference(ReadString(reader), ReadVersion(reader));

			var constants = new LValue[ReadCount(reader, "constants")];
			for (var i = 0; i < constants.Length; i++) {
				var type = ReadType(reader);
				var bits = reader.ReadUInt64();
				constants[i] = new LValue(type, bits);
			}

			var strings = new string[ReadCount(reader, "strings")];
			for (var i = 0; i < strings.Length; i++) strings[i] = ReadString(reader);

			var hostImports = new LHostImport[ReadCount(reader, "host imports")];
			for (var i = 0; i < hostImports.Length; i++) {
				var importName = ReadString(reader);
				var signature = ReadSignature(reader);
				hostImports[i] = new LHostImport(importName, signature.ReturnType, signature.Parameters);
			}

			var functionImports = new LFunctionImport[ReadCount(reader, "function imports")];
			for (var i = 0; i < functionImports.Length; i++) {
				var assemblyName = ReadString(reader);
				var functionName = ReadString(reader);
				var signature = ReadSignature(reader);
				functionImports[i] = new LFunctionImport(assemblyName, functionName, signature.ReturnType,
					signature.Parameters);
			}

			var functions = new LFunction[ReadCount(reader, "functions")];
			for (var i = 0; i < functions.Length; i++) {
				var functionName = ReadString(reader);
				var isExported = reader.ReadBoolean();
				var executionHint = ReadEnum<LumineFunctionExecutionHint>(reader.ReadByte(), "function execution hint");
				var signature = ReadSignature(reader);

				var registerTypes = new LType[ReadCount(reader, "registers")];
				for (var r = 0; r < registerTypes.Length; r++) registerTypes[r] = ReadType(reader);

				var code = new Instruction[ReadCount(reader, "instructions")];
				for (var pc = 0; pc < code.Length; pc++) {
					var op = ReadEnum<OpCode>(reader.ReadByte(), "opcode");
					code[pc] = new Instruction(op, reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
						reader.ReadInt32());
				}

				functions[i] = new LFunction(functionName, signature.ReturnType, signature.Parameters, registerTypes,
					code, isExported, executionHint);
			}

			LumineTypeDescriptor[] types;
			{
				types = new LumineTypeDescriptor[ReadCount(reader, "reflection types")];
				for (var i = 0; i < types.Length; i++) {
					var typeId = reader.ReadUInt64();
					var typeName = ReadString(reader);
					var typeKind = ReadString(reader);
					var typeSize = reader.ReadInt32();
					var baseTypeId = reader.ReadUInt64();
					var isManaged = reader.ReadBoolean();
					var attributes = ReadStrings(reader, "type attributes");
					var members = new LumineMemberDescriptor[ReadCount(reader, "reflection members")];
					for (var m = 0; m < members.Length; m++) {
						var memberId = reader.ReadUInt64();
						var memberName = ReadString(reader);
						var memberKind = ReadString(reader);
						var signatureText = ReadString(reader);
						var isPublic = reader.ReadBoolean();
						var offset = reader.ReadInt32();
						var memberAttributes = ReadStrings(reader, "member attributes");
						members[m] = new LumineMemberDescriptor(memberId, memberName, memberKind, signatureText,
							isPublic, offset, memberAttributes);
					}
					types[i] = new LumineTypeDescriptor(typeId, typeName, typeKind, members, typeSize, baseTypeId,
						isManaged, attributes);
				}
			}

			LumineGlobal[] globals;
			{
				globals = new LumineGlobal[ReadCount(reader, "module globals")];
				for (var i = 0; i < globals.Length; i++) {
					var globalName = ReadString(reader);
					var initial = new LValue(ReadType(reader), reader.ReadUInt64());
					var mutable = reader.ReadBoolean();
					var storageBytes = reader.ReadInt32();
					var storageAlignment = reader.ReadInt32();
					var dataLength = reader.ReadInt32();
					if (storageBytes < 0 || storageBytes > 64 * 1024 * 1024 || dataLength < 0 ||
						dataLength > storageBytes)
						throw new LumineLoadException($"Invalid raw global storage for '{globalName}'.");
					var data = dataLength == 0 ? null : reader.ReadBytes(dataLength);
					if (data is not null && data.Length != dataLength)
						throw new LumineLoadException($"Truncated raw global storage for '{globalName}'.");
					globals[i] = new LumineGlobal(globalName, initial, mutable, storageBytes, data, storageAlignment);
				}
			}

			var assembly = new LumineAssembly(name) {
				Version = version,
				Kind = kind,
				Abi = abi,
				RequiredCapabilities = requiredCapabilities,
				EntryFunction = entry,
				References = references,
				Constants = constants,
				Strings = strings,
				HostImports = hostImports,
				FunctionImports = functionImports,
				Functions = functions,
				Types = types,
				Globals = globals
			};

			ValidateAfterRead(assembly);
			LumineVerifier.Verify(assembly);
			return assembly;
		} catch (EndOfStreamException ex) {
			throw new LumineLoadException("Truncated Lumine assembly.", ex);
		} catch (IOException ex) {
			throw new LumineLoadException("Could not read Lumine assembly.", ex);
		}
	}

	private static void ValidateForWrite(LumineAssembly assembly) {
		if (assembly.Kind == LumineAssemblyKind.Executable) {
			if ((uint)assembly.EntryFunction >= (uint)assembly.Functions.Length)
				throw new LumineLoadException("Executable assembly must have a valid entry function.");
		} else if (assembly.EntryFunction != LumineAssembly.NoEntryPoint) {
			throw new LumineLoadException("Library assembly cannot declare an entry function.");
		}

		if (assembly.PointerSize is not (4 or 8))
			throw new LumineLoadException("Pointer size must be 4 or 8.");
	}

	private static void ValidateAfterRead(LumineAssembly assembly) => ValidateForWrite(assembly);

	private static void WriteSignature(BinaryWriter writer, LType returnType, IReadOnlyList<LType> parameterTypes) {
		writer.Write((byte)returnType);
		writer.Write(parameterTypes.Count);
		for (var i = 0; i < parameterTypes.Count; i++) writer.Write((byte)parameterTypes[i]);
	}

	private static (LType ReturnType, LType[] Parameters) ReadSignature(BinaryReader reader) {
		var returnType = ReadType(reader);
		var parameters = new LType[ReadCount(reader, "parameters")];
		for (var i = 0; i < parameters.Length; i++) parameters[i] = ReadType(reader);
		return (returnType, parameters);
	}

	private static void WriteStrings(BinaryWriter writer, IReadOnlyList<string> values) {
		writer.Write(values.Count);
		for (var i = 0; i < values.Count; i++) WriteString(writer, values[i]);
	}

	private static string[] ReadStrings(BinaryReader reader, string table) {
		var result = new string[ReadCount(reader, table)];
		for (var i = 0; i < result.Length; i++) result[i] = ReadString(reader);
		return result;
	}

	private static void WriteVersion(BinaryWriter writer, LVersion version) {
		writer.Write(version.Major);
		writer.Write(version.Minor);
		writer.Write(version.Patch);
	}

	private static LVersion ReadVersion(BinaryReader reader) =>
		new(reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16());

	private static void WriteString(BinaryWriter writer, string value) {
		var bytes = Encoding.UTF8.GetBytes(value);
		writer.Write(bytes.Length);
		writer.Write(bytes);
	}

	private static string ReadString(BinaryReader reader) {
		var byteCount = reader.ReadInt32();
		if (byteCount < 0 || byteCount > MaxStringBytes)
			throw new LumineLoadException($"Invalid string byte length {byteCount}.");
		var bytes = reader.ReadBytes(byteCount);
		if (bytes.Length != byteCount) throw new EndOfStreamException();
		return Encoding.UTF8.GetString(bytes);
	}

	private static int ReadCount(BinaryReader reader, string table) {
		var count = reader.ReadInt32();
		if (count < 0 || count > MaxTableItems)
			throw new LumineLoadException($"Invalid {table} count {count}.");
		return count;
	}

	private static LType ReadType(BinaryReader reader) => ReadEnum<LType>(reader.ReadByte(), "Lumine type");

	private static T ReadEnum<T>(byte raw, string what) where T : struct, Enum {
		var value = (T)Enum.ToObject(typeof(T), raw);
		if (!Enum.IsDefined(typeof(T), value)) throw new LumineLoadException($"Invalid {what} value {raw}.");
		return value;
	}
}
