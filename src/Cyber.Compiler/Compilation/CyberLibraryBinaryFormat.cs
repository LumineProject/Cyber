using System.Buffers.Binary;
using System.Text;
using Cyber.Compiler.Lowering;

namespace Cyber.Compiler.Compilation;

internal sealed record CyberLibrarySection(string Tag, uint Flags, long Offset, long Size);

internal sealed class CyberLibraryBinaryDocument {
	private readonly IReadOnlyDictionary<string, CyberLibrarySection> _sections;
	private readonly IReadOnlyCollection<string> _sectionNames;

	public CyberLibraryBinaryDocument(
		string path,
		CyberLibraryManifest manifest,
		CyberLibrarySymbols symbols,
		IReadOnlyList<CyberLibraryDependency> dependencies,
		CyberLibraryStringTable strings,
		IReadOnlyDictionary<string, CyberLibrarySection> sections) {
		Path = path;
		Manifest = manifest;
		Symbols = symbols;
		Dependencies = dependencies;
		Strings = strings;
		_sections = sections;
		_sectionNames = sections.Keys.ToArray();
	}

	public string Path { get; }
	public CyberLibraryManifest Manifest { get; }
	public CyberLibrarySymbols Symbols { get; }
	public IReadOnlyList<CyberLibraryDependency> Dependencies { get; }
	internal CyberLibraryStringTable Strings { get; }
	public IReadOnlyCollection<string> Sections => _sectionNames;
	public bool HasSection(string tag) => _sections.ContainsKey(tag);
	internal CyberLibrarySection GetSection(string tag) => _sections.TryGetValue(tag, out var section)
		? section
		: throw new InvalidDataException($"Cyber library '{Path}' is missing required section '{tag}'.");
}

internal sealed class CyberLibraryStringTable {
	private readonly string[] _values;
	private readonly Dictionary<string, uint> _indices;

	public CyberLibraryStringTable(IEnumerable<string> values) {
		_values = values.ToArray();
		_indices = new Dictionary<string, uint>(_values.Length, StringComparer.Ordinal);
		for (var i = 0; i < _values.Length; i++) {
			if (!_indices.TryAdd(_values[i], checked((uint)i)))
				throw new InvalidDataException($"CYLIB STRS contains duplicate string '{_values[i]}'.");
		}
	}

	public IReadOnlyList<string> Values => _values;
	public uint IndexOf(string value) => _indices.TryGetValue(value, out var index)
		? index
		: throw new InvalidOperationException($"String '{value}' was not interned before CYLIB serialization.");

	public uint IndexOfNullable(string? value) => value is null ? uint.MaxValue : IndexOf(value);

	public string Get(uint index) {
		if (index >= _values.Length)
			throw new InvalidDataException($"CYLIB string index {index} is outside STRS ({_values.Length} entries).");
		return _values[index];
	}

	public string? GetNullable(uint index) => index == uint.MaxValue ? null : Get(index);
}

public static class CyberLibraryBinaryFormat {
	private static readonly byte[] Magic = "CYLB"u8.ToArray();
	public const ushort FormatVersion = 1;
	public const ushort HeaderSize = 32;
	public const int SectionEntrySize = 24;
	private const int MaxSections = 64;
	private const int MaxItems = 1_000_000;
	private const int MaxStringBytes = 64 * 1024 * 1024;
	private const long MaxSectionBytes = 512L * 1024 * 1024;

	public const string StringsSection = "STRS";
	public const string ManifestSection = "MANF";
	public const string DependenciesSection = "DEPS";
	public const string SymbolsSection = "SYMB";
	public const string IrSection = "IRBC";
	public const string NativeSection = "NATV";
	public const string DebugSection = "DBUG";
	// Portable Cyber source/template payload. Unlike IRBC this retains generic bodies
	// and target `when` declarations so consumers can instantiate/re-lower them.
	public const string SourceSection = "CSRC";

	internal static CyberLibraryBinaryDocument Open(string path) {
		var fullPath = Path.GetFullPath(path);
		using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
		if (stream.Length < HeaderSize)
			throw new InvalidDataException($"Cyber library '{fullPath}' is truncated.");

		Span<byte> prefix = stackalloc byte[4];
		ReadExactly(stream, prefix);
		if (prefix.SequenceEqual("PK\x03\x04"u8))
			throw new InvalidDataException(
				$"Cyber library '{fullPath}' uses the obsolete pre-public ZIP-based CYLIB container. Repack it with the current 'cyberc pack-library' command.");
		if (!prefix.SequenceEqual(Magic))
			throw new InvalidDataException($"Cyber library '{fullPath}' has invalid magic; expected CYLB.");

		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var version = reader.ReadUInt16();
		var headerSize = reader.ReadUInt16();
		var flags = reader.ReadUInt32();
		var sectionCount = reader.ReadUInt32();
		var directoryOffset = reader.ReadUInt64();
		var reserved = reader.ReadUInt64();

		if (version != FormatVersion)
			throw new InvalidDataException($"Cyber library '{fullPath}' uses unsupported CYLIB format v{version}; this toolchain supports v{FormatVersion}.");
		if (headerSize != HeaderSize)
			throw new InvalidDataException($"Cyber library '{fullPath}' has unsupported header size {headerSize}.");
		if (flags != 0 || reserved != 0)
			throw new InvalidDataException($"Cyber library '{fullPath}' uses unsupported header flags/reserved fields.");
		if (sectionCount is < 4 or > MaxSections)
			throw new InvalidDataException($"Cyber library '{fullPath}' has invalid section count {sectionCount}.");
		if (directoryOffset != HeaderSize)
			throw new InvalidDataException($"Cyber library '{fullPath}' has unsupported section directory offset {directoryOffset}.");

		var directoryBytes = checked((long)sectionCount * SectionEntrySize);
		if ((long)directoryOffset + directoryBytes > stream.Length)
			throw new InvalidDataException($"Cyber library '{fullPath}' has a truncated section directory.");

		stream.Position = (long)directoryOffset;
		var sections = new Dictionary<string, CyberLibrarySection>(StringComparer.Ordinal);
		for (var i = 0; i < sectionCount; i++) {
			var tagBytes = reader.ReadBytes(4);
			if (tagBytes.Length != 4 || tagBytes.Any(b => b is < 0x20 or > 0x7E))
				throw new InvalidDataException($"Cyber library '{fullPath}' contains an invalid section tag.");
			var tag = Encoding.ASCII.GetString(tagBytes);
			var sectionFlags = reader.ReadUInt32();
			var offset = checked((long)reader.ReadUInt64());
			var size = checked((long)reader.ReadUInt64());
			if (sectionFlags != 0)
				throw new InvalidDataException($"Cyber library '{fullPath}' section '{tag}' uses unsupported flags 0x{sectionFlags:X8}.");
			if (size < 0 || size > MaxSectionBytes || offset < 0 || offset > stream.Length ||
				size > stream.Length - offset)
				throw new InvalidDataException($"Cyber library '{fullPath}' section '{tag}' is outside the file bounds.");
			if (!sections.TryAdd(tag, new CyberLibrarySection(tag, sectionFlags, offset, size)))
				throw new InvalidDataException($"Cyber library '{fullPath}' contains duplicate section '{tag}'.");
		}

		ValidateNoOverlap(fullPath, sections.Values, checked((long)directoryOffset + directoryBytes));
		foreach (var required in new[] { StringsSection, ManifestSection, DependenciesSection, SymbolsSection })
			if (!sections.ContainsKey(required))
				throw new InvalidDataException($"Cyber library '{fullPath}' is missing required section '{required}'.");

		var strings = ReadStringTable(stream, sections[StringsSection], fullPath);
		var manifest = ReadManifest(stream, sections[ManifestSection], strings, fullPath);
		var dependencies = ReadDependencies(stream, sections[DependenciesSection], strings, fullPath);
		var symbols = ReadSymbols(stream, sections[SymbolsSection], strings, fullPath);
		ValidateSymbols(symbols, fullPath);
		if (string.Equals(manifest.ImplementationKind, "portable-ir-templates", StringComparison.Ordinal)
			&& (!sections.ContainsKey(IrSection) || !sections.ContainsKey(SourceSection)))
			throw new InvalidDataException($"CYLIB '{fullPath}' requires both IRBC and template declarations (CSRC).");
		if (string.Equals(manifest.ImplementationKind, "portable-source", StringComparison.Ordinal))
			throw new InvalidDataException($"CYLIB '{fullPath}' uses a source-only implementation; rebuild using the verified IR packer.");
		if (EnumerateFunctions(symbols).Any(item => string.Equals(item.Function.ImplementationKind, "portable-ir",
			StringComparison.Ordinal))
			&& !sections.ContainsKey(IrSection))
			throw new InvalidDataException($"Cyber library '{fullPath}' declares portable-ir functions but has no IRBC section.");
		if (EnumerateFunctions(symbols).Any(item => string.Equals(item.Function.ImplementationKind, "portable-source",
			StringComparison.Ordinal))
			&& !sections.ContainsKey(SourceSection))
			throw new InvalidDataException($"Cyber library '{fullPath}' declares portable-source functions but has no CSRC section.");
		if (EnumerateFunctions(symbols).Any(item => string.Equals(item.Function.ImplementationKind, "native",
			StringComparison.Ordinal))
			&& !sections.ContainsKey(NativeSection))
			throw new InvalidDataException($"Cyber library '{fullPath}' declares native functions but has no NATV section.");
		if (sections.ContainsKey(DebugSection) && !sections.ContainsKey(IrSection))
			throw new InvalidDataException($"Cyber library '{fullPath}' contains DBUG metadata without an IRBC payload.");
		return new CyberLibraryBinaryDocument(fullPath, manifest, symbols, dependencies, strings, sections);
	}

	public static void Write(
		string path,
		CyberLibraryManifest manifest,
		CyberLibrarySymbols symbols,
		IReadOnlyList<CyberLibraryDependency>? dependencies = null,
		CyberLowModule? portableIr = null,
		IReadOnlyList<CyberNativePayload>? nativePayloads = null,
		CyberLibraryDebugInfo? debugInfo = null,
		string? embeddedSource = null) {
		dependencies ??= Array.Empty<CyberLibraryDependency>();
		nativePayloads ??= Array.Empty<CyberNativePayload>();
		ValidateManifestForWrite(manifest);
		ValidateDependenciesForWrite(dependencies);
		ValidateSymbols(symbols, path);
		ValidatePayloadBindings(symbols, portableIr, nativePayloads, path);
		if (EnumerateFunctions(symbols).Any(item => string.Equals(item.Function.ImplementationKind, "portable-source",
			StringComparison.Ordinal))
			&& embeddedSource is null)
			throw new InvalidDataException($"CYLIB '{path}' declares portable-source functions but no embedded Cyber source was supplied.");

		var stringsBuilder = new CyberLibraryStringTableBuilder();
		CollectStrings(stringsBuilder, manifest, symbols, dependencies, portableIr, nativePayloads);
		var strings = stringsBuilder.Build();

		var payloads = new List<(string Tag, byte[] Data)> {
			(StringsSection, WriteStringTable(strings)),
			(ManifestSection, WriteManifest(manifest, strings)),
			(DependenciesSection, WriteDependencies(dependencies, strings)),
			(SymbolsSection, WriteSymbols(symbols, strings))
		};
		if (portableIr is not null)
			payloads.Add((IrSection, CyberLibraryIrCodec.Write(portableIr, strings)));
		if (nativePayloads.Count != 0)
			payloads.Add((NativeSection, WriteNativePayloads(nativePayloads, strings)));
		if (embeddedSource is not null)
			payloads.Add((SourceSection, Encoding.UTF8.GetBytes(embeddedSource)));
		if (debugInfo is not null) {
			if (portableIr is null)
				throw new InvalidDataException("CYLIB DBUG metadata requires an IRBC payload.");
			payloads.Add((DebugSection, CyberLibraryDebugCodec.WriteEmbedded(debugInfo, portableIr)));
		}

		var directorySize = checked(payloads.Count * SectionEntrySize);
		var cursor = Align8(HeaderSize + directorySize);
		var descriptors = new List<CyberLibrarySection>(payloads.Count);
		foreach (var payload in payloads) {
			descriptors.Add(new CyberLibrarySection(payload.Tag, 0, cursor, payload.Data.LongLength));
			cursor = Align8(checked(cursor + payload.Data.LongLength));
		}

		var fullPath = Path.GetFullPath(path);
		var directory = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
		using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(FormatVersion);
		writer.Write(HeaderSize);
		writer.Write(0u);
		writer.Write(checked((uint)payloads.Count));
		writer.Write((ulong)HeaderSize);
		writer.Write(0UL);

		foreach (var descriptor in descriptors) {
			writer.Write(Encoding.ASCII.GetBytes(descriptor.Tag));
			writer.Write(descriptor.Flags);
			writer.Write(checked((ulong)descriptor.Offset));
			writer.Write(checked((ulong)descriptor.Size));
		}

		for (var i = 0; i < payloads.Count; i++) {
			PadTo(stream, descriptors[i].Offset);
			writer.Write(payloads[i].Data);
		}
	}

	internal static string ReadEmbeddedSource(CyberLibraryBinaryDocument document) {
		var section = document.GetSection(SourceSection);
		using var stream = OpenSection(document.Path, section);
		using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
			detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
		return reader.ReadToEnd();
	}

	internal static CyberLowModule ReadPortableIr(CyberLibraryBinaryDocument document, bool allowDeprecatedIrOpcodes) {
		var section = document.GetSection(IrSection);
		using var stream = OpenSection(document.Path, section);
		var module = CyberLibraryIrCodec.Read(stream, document.Strings, allowDeprecatedIrOpcodes, document.Path);
		ValidatePortableIrBindings(document.Symbols, module, document.Path);
		return module;
	}

	internal static CyberLibraryDebugInfo? ReadEmbeddedDebugInfo(CyberLibraryBinaryDocument document,
		CyberLowModule portableIr) {
		if (!document.HasSection(DebugSection)) return null;
		var section = document.GetSection(DebugSection);
		using var stream = OpenSection(document.Path, section);
		return CyberLibraryDebugCodec.ReadEmbedded(stream, portableIr, document.Path);
	}

	internal static IReadOnlyList<CyberNativePayload> ReadNativePayloads(CyberLibraryBinaryDocument document) {
		var section = document.GetSection(NativeSection);
		using var stream = OpenSection(document.Path, section);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
		var count = ReadCount(reader, "native payload", document.Path);
		var descriptors = new (string Triple, string Format, string? Entry, long Offset, long Size)[count];
		var dataStart = checked(4L + (long)count * 32L);
		for (var i = 0; i < count; i++) {
			var triple = document.Strings.Get(reader.ReadUInt32());
			var format = document.Strings.Get(reader.ReadUInt32());
			var entry = document.Strings.GetNullable(reader.ReadUInt32());
			var flags = reader.ReadUInt32();
			var offset = checked((long)reader.ReadUInt64());
			var size = checked((long)reader.ReadUInt64());
			if (flags != 0 || offset < 0 || size < 0 || offset < dataStart || offset > section.Size ||
				size > section.Size - offset)
				throw new InvalidDataException($"Cyber library '{document.Path}' contains an invalid NATV payload descriptor.");
			if (string.IsNullOrWhiteSpace(triple) || string.IsNullOrWhiteSpace(format) || size == 0)
				throw new InvalidDataException($"Cyber library '{document.Path}' contains an empty/invalid NATV payload descriptor.");
			descriptors[i] = (triple, format, entry, offset, size);
		}

		var seenNative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var descriptor in descriptors) {
			var key = $"{descriptor.Triple}\0{descriptor.Format}\0{descriptor.Entry}";
			if (!seenNative.Add(key))
				throw new InvalidDataException($"Cyber library '{document.Path}' contains duplicate NATV payload '{descriptor.Triple}'/'{descriptor.Format}'.");
		}
		var orderedNative = descriptors.OrderBy(descriptor => descriptor.Offset).ToArray();
		var previousNativeEnd = dataStart;
		foreach (var descriptor in orderedNative) {
			if (descriptor.Offset < previousNativeEnd)
				throw new InvalidDataException($"Cyber library '{document.Path}' contains overlapping NATV payload data.");
			previousNativeEnd = checked(descriptor.Offset + descriptor.Size);
		}

		var result = new CyberNativePayload[count];
		for (var i = 0; i < count; i++) {
			stream.Position = descriptors[i].Offset;
			var data = new byte[checked((int)descriptors[i].Size)];
			ReadExactly(stream, data);
			result[i] = new CyberNativePayload(descriptors[i].Triple, descriptors[i].Format,
				descriptors[i].Entry, data);
		}
		return result;
	}

	private static void CollectStrings(
		CyberLibraryStringTableBuilder builder,
		CyberLibraryManifest manifest,
		CyberLibrarySymbols symbols,
		IReadOnlyList<CyberLibraryDependency> dependencies,
		CyberLowModule? portableIr,
		IReadOnlyList<CyberNativePayload> nativePayloads) {
		builder.Add(manifest.Module);
		builder.Add(manifest.Version);
		builder.Add(manifest.Description);
		builder.Add(manifest.ImplementationKind);
		builder.Add(manifest.RuntimeFramework);
		builder.Add(manifest.MinimumRuntimeVersion);
		builder.Add(manifest.MaximumRuntimeVersionExclusive);

		foreach (var dependency in dependencies) {
			builder.Add(dependency.Module);
			builder.Add(dependency.MinimumVersion);
			builder.Add(dependency.MaximumVersionExclusive);
		}
		foreach (var type in symbols.Types) {
			builder.Add(type.Kind);
			builder.Add(type.Name);
			builder.Add(type.Visibility);
			foreach (var parameter in type.TypeParameters) builder.Add(parameter);
			foreach (var field in type.Fields) {
				builder.Add(field.Name);
				builder.Add(field.Type);
				builder.Add(field.Visibility);
			}
			foreach (var function in type.Functions) CollectFunctionStrings(builder, function);
			foreach (var variant in type.Variants) {
				builder.Add(variant.Name);
				foreach (var field in variant.Fields) {
					builder.Add(field.Name);
					builder.Add(field.Type);
				}
			}
		}
		foreach (var function in symbols.Functions) CollectFunctionStrings(builder, function);

		if (portableIr is not null) {
			builder.Add(portableIr.Name);
			foreach (var value in portableIr.Strings) builder.Add(value);
			foreach (var import in portableIr.HostImports) builder.Add(import.Name);
			foreach (var function in portableIr.Functions) {
				builder.Add(function.Name);
				builder.Add(function.DebugInfo?.DisplayName);
				builder.Add(function.DebugInfo?.SourcePath);
				builder.Add(function.DebugInfo?.OverloadKey);
			}
			foreach (var type in portableIr.TypeMetadata) {
				builder.Add(type.Name);
				builder.Add(type.Kind);
				foreach (var attribute in type.Attributes) builder.Add(attribute);
				foreach (var member in type.Members) {
					builder.Add(member.Name);
					builder.Add(member.Kind);
					builder.Add(member.Signature);
					foreach (var attribute in member.Attributes) builder.Add(attribute);
				}
			}
		}
		foreach (var payload in nativePayloads) {
			builder.Add(payload.TargetTriple);
			builder.Add(payload.Format);
			builder.Add(payload.EntryPoint);
		}
	}

	private static void CollectFunctionStrings(CyberLibraryStringTableBuilder builder, CyberLibraryFunction function) {
		builder.Add(function.Name);
		builder.Add(function.ReturnType);
		builder.Add(function.Visibility);
		builder.Add(function.RuntimeImport);
		builder.Add(function.Throws);
		builder.Add(function.ImplementationKind);
		foreach (var parameter in function.Parameters) {
			builder.Add(parameter.Name);
			builder.Add(parameter.Type);
		}
	}

	private static byte[] WriteStringTable(CyberLibraryStringTable strings) {
		var utf8 = new UTF8Encoding(false, true);
		var encoded = strings.Values.Select(utf8.GetBytes).ToArray();
		var dataSize = encoded.Sum(b => b.Length);
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(checked((uint)encoded.Length));
		writer.Write(checked((uint)dataSize));
		uint offset = 0;
		writer.Write(offset);
		foreach (var bytes in encoded) {
			offset = checked(offset + (uint)bytes.Length);
			writer.Write(offset);
		}
		foreach (var bytes in encoded) writer.Write(bytes);
		return stream.ToArray();
	}

	private static CyberLibraryStringTable ReadStringTable(Stream file, CyberLibrarySection section, string path) {
		using var stream = CopySection(file, section);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var count = ReadCount(reader, "string", path);
		var dataSize = reader.ReadUInt32();
		if (dataSize > MaxStringBytes)
			throw new InvalidDataException($"Cyber library '{path}' STRS data is too large.");
		var offsets = new uint[count + 1];
		for (var i = 0; i < offsets.Length; i++) offsets[i] = reader.ReadUInt32();
		if (offsets[0] != 0 || offsets[^1] != dataSize)
			throw new InvalidDataException($"Cyber library '{path}' has an invalid STRS offset table.");
		for (var i = 1; i < offsets.Length; i++)
			if (offsets[i] < offsets[i - 1])
				throw new InvalidDataException($"Cyber library '{path}' has non-monotonic STRS offsets.");
		var data = reader.ReadBytes(checked((int)dataSize));
		if (data.Length != dataSize || stream.Position != stream.Length)
			throw new InvalidDataException($"Cyber library '{path}' STRS section is truncated or has trailing bytes.");
		var utf8 = new UTF8Encoding(false, true);
		var values = new string[count];
		for (var i = 0; i < count; i++)
			values[i] = utf8.GetString(data, checked((int)offsets[i]), checked((int)(offsets[i + 1] - offsets[i])));
		return new CyberLibraryStringTable(values);
	}

	private static byte[] WriteManifest(CyberLibraryManifest manifest, CyberLibraryStringTable strings) {
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(strings.IndexOf(manifest.Module));
		writer.Write(strings.IndexOf(manifest.Version));
		writer.Write(strings.IndexOf(manifest.Description));
		writer.Write(strings.IndexOf(manifest.ImplementationKind));
		writer.Write(strings.IndexOf(manifest.RuntimeFramework));
		writer.Write(strings.IndexOf(manifest.MinimumRuntimeVersion));
		writer.Write(strings.IndexOfNullable(manifest.MaximumRuntimeVersionExclusive));
		writer.Write(0u);
		return stream.ToArray();
	}

	private static CyberLibraryManifest ReadManifest(Stream file, CyberLibrarySection section,
		CyberLibraryStringTable strings, string path) {
		using var stream = CopySection(file, section);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
		if (stream.Length != 32)
			throw new InvalidDataException($"Cyber library '{path}' MANF section must be exactly 32 bytes in CYLIB v1.");
		var module = strings.Get(reader.ReadUInt32());
		var version = strings.Get(reader.ReadUInt32());
		var description = strings.Get(reader.ReadUInt32());
		var implementation = strings.Get(reader.ReadUInt32());
		var runtimeFramework = strings.Get(reader.ReadUInt32());
		var minimumRuntime = strings.Get(reader.ReadUInt32());
		var maximumRuntime = strings.GetNullable(reader.ReadUInt32());
		var flags = reader.ReadUInt32();
		if (flags != 0)
			throw new InvalidDataException($"Cyber library '{path}' MANF uses unsupported flags 0x{flags:X8}.");
		var manifest = new CyberLibraryManifest("cyber-library", FormatVersion, module, version, description,
			implementation, runtimeFramework, minimumRuntime, maximumRuntime);
		ValidateManifestForWrite(manifest);
		return manifest;
	}

	private static byte[] WriteDependencies(IReadOnlyList<CyberLibraryDependency> dependencies,
		CyberLibraryStringTable strings) {
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(checked((uint)dependencies.Count));
		foreach (var dependency in dependencies) {
			writer.Write(strings.IndexOf(dependency.Module));
			writer.Write(strings.IndexOf(dependency.MinimumVersion));
			writer.Write(strings.IndexOfNullable(dependency.MaximumVersionExclusive));
			writer.Write(dependency.Optional ? 1u : 0u);
		}
		return stream.ToArray();
	}

	private static CyberLibraryDependency[] ReadDependencies(Stream file, CyberLibrarySection section,
		CyberLibraryStringTable strings, string path) {
		using var stream = CopySection(file, section);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
		var count = ReadCount(reader, "dependency", path);
		var dependencies = new CyberLibraryDependency[count];
		for (var i = 0; i < count; i++) {
			var module = strings.Get(reader.ReadUInt32());
			var minimum = strings.Get(reader.ReadUInt32());
			var maximum = strings.GetNullable(reader.ReadUInt32());
			var flags = reader.ReadUInt32();
			if ((flags & ~1u) != 0)
				throw new InvalidDataException($"Cyber library '{path}' dependency '{module}' uses unsupported flags 0x{flags:X8}.");
			dependencies[i] = new CyberLibraryDependency(module, minimum, maximum, (flags & 1) != 0);
		}
		if (stream.Position != stream.Length)
			throw new InvalidDataException($"Cyber library '{path}' DEPS section has trailing bytes.");
		ValidateDependenciesForWrite(dependencies);
		return dependencies;
	}

	private static byte[] WriteSymbols(CyberLibrarySymbols symbols, CyberLibraryStringTable strings) {
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(checked((uint)symbols.Types.Count));
		foreach (var type in symbols.Types) WriteType(writer, type, strings);
		writer.Write(checked((uint)symbols.Functions.Count));
		foreach (var function in symbols.Functions) WriteFunction(writer, function, strings);
		return stream.ToArray();
	}

	private static CyberLibrarySymbols ReadSymbols(Stream file, CyberLibrarySection section,
		CyberLibraryStringTable strings, string path) {
		using var stream = CopySection(file, section);
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
		var typeCount = ReadCount(reader, "type symbol", path);
		var types = new CyberLibraryType[typeCount];
		for (var i = 0; i < typeCount; i++) types[i] = ReadType(reader, strings, path);
		var functionCount = ReadCount(reader, "top-level function symbol", path);
		var functions = new CyberLibraryFunction[functionCount];
		for (var i = 0; i < functionCount; i++) functions[i] = ReadFunction(reader, strings, path);
		if (stream.Position != stream.Length)
			throw new InvalidDataException($"Cyber library '{path}' SYMB section has trailing bytes.");
		return new CyberLibrarySymbols(types, functions);
	}

	private static void WriteType(BinaryWriter writer, CyberLibraryType type, CyberLibraryStringTable strings) {
		writer.Write(strings.IndexOf(type.Kind));
		writer.Write(strings.IndexOf(type.Name));
		writer.Write(strings.IndexOf(type.Visibility));
		writer.Write(0u);
		writer.Write(checked((uint)type.TypeParameters.Count));
		foreach (var parameter in type.TypeParameters) writer.Write(strings.IndexOf(parameter));
		writer.Write(checked((uint)type.Fields.Count));
		foreach (var field in type.Fields) {
			writer.Write(strings.IndexOf(field.Name));
			writer.Write(strings.IndexOf(field.Type));
			writer.Write(strings.IndexOf(field.Visibility));
			writer.Write((field.IsStatic ? 1u : 0u) | (field.IsConst ? 2u : 0u));
		}
		writer.Write(checked((uint)type.Functions.Count));
		foreach (var function in type.Functions) WriteFunction(writer, function, strings);
		writer.Write(checked((uint)type.Variants.Count));
		foreach (var variant in type.Variants) {
			writer.Write(strings.IndexOf(variant.Name));
			writer.Write(checked((uint)variant.Fields.Count));
			foreach (var field in variant.Fields) {
				writer.Write(strings.IndexOf(field.Name));
				writer.Write(strings.IndexOf(field.Type));
			}
		}
	}

	private static CyberLibraryType ReadType(BinaryReader reader, CyberLibraryStringTable strings, string path) {
		var kind = strings.Get(reader.ReadUInt32());
		var name = strings.Get(reader.ReadUInt32());
		var visibility = strings.Get(reader.ReadUInt32());
		var flags = reader.ReadUInt32();
		if (flags != 0) throw new InvalidDataException($"Cyber library '{path}' type '{name}' uses unsupported flags 0x{flags:X8}.");
		var typeParameterCount = ReadCount(reader, "type parameter", path);
		var typeParameters = new string[typeParameterCount];
		for (var i = 0; i < typeParameterCount; i++) typeParameters[i] = strings.Get(reader.ReadUInt32());
		var fieldCount = ReadCount(reader, "field", path);
		var fields = new CyberLibraryField[fieldCount];
		for (var i = 0; i < fieldCount; i++) {
			var fieldName = strings.Get(reader.ReadUInt32());
			var type = strings.Get(reader.ReadUInt32());
			var fieldVisibility = strings.Get(reader.ReadUInt32());
			var fieldFlags = reader.ReadUInt32();
			if ((fieldFlags & ~3u) != 0) throw new InvalidDataException($"Cyber library '{path}' field '{name}.{fieldName}' uses unsupported flags.");
			fields[i] = new CyberLibraryField(fieldName, type, fieldVisibility, (fieldFlags & 1) != 0,
				(fieldFlags & 2) != 0);
		}
		var functionCount = ReadCount(reader, "member function", path);
		var functions = new CyberLibraryFunction[functionCount];
		for (var i = 0; i < functionCount; i++) functions[i] = ReadFunction(reader, strings, path);
		var variantCount = ReadCount(reader, "enum variant", path);
		var variants = new CyberLibraryVariant[variantCount];
		for (var i = 0; i < variantCount; i++) {
			var variantName = strings.Get(reader.ReadUInt32());
			var variantFieldCount = ReadCount(reader, "enum variant field", path);
			var variantFields = new CyberLibraryVariantField[variantFieldCount];
			for (var j = 0; j < variantFieldCount; j++)
				variantFields[j] = new CyberLibraryVariantField(strings.Get(reader.ReadUInt32()),
					strings.Get(reader.ReadUInt32()));
			variants[i] = new CyberLibraryVariant(variantName, variantFields);
		}
		return new CyberLibraryType(kind, name, typeParameters, fields, functions, variants, visibility);
	}

	private static void WriteFunction(BinaryWriter writer, CyberLibraryFunction function,
		CyberLibraryStringTable strings) {
		writer.Write(strings.IndexOf(function.Name));
		writer.Write(strings.IndexOf(function.ReturnType));
		writer.Write(strings.IndexOf(function.Visibility));
		var flags = (function.IsStatic ? 1u : 0u) | (function.IsPure ? 2u : 0u) | (function.Throwable ? 4u : 0u);
		writer.Write(flags);
		writer.Write(strings.IndexOfNullable(function.RuntimeImport));
		writer.Write(strings.IndexOfNullable(function.Throws));
		writer.Write(strings.IndexOf(function.ImplementationKind));
		writer.Write(checked((uint)function.Parameters.Count));
		foreach (var parameter in function.Parameters) {
			writer.Write(strings.IndexOf(parameter.Name));
			writer.Write(strings.IndexOf(parameter.Type));
		}
	}

	private static CyberLibraryFunction ReadFunction(BinaryReader reader, CyberLibraryStringTable strings,
		string path) {
		var name = strings.Get(reader.ReadUInt32());
		var returnType = strings.Get(reader.ReadUInt32());
		var visibility = strings.Get(reader.ReadUInt32());
		var flags = reader.ReadUInt32();
		if ((flags & ~7u) != 0) throw new InvalidDataException($"Cyber library '{path}' function '{name}' uses unsupported flags.");
		var runtimeImport = strings.GetNullable(reader.ReadUInt32());
		var throws = strings.GetNullable(reader.ReadUInt32());
		var implementation = strings.Get(reader.ReadUInt32());
		var parameterCount = ReadCount(reader, "function parameter", path);
		var parameters = new CyberLibraryParameter[parameterCount];
		for (var i = 0; i < parameterCount; i++)
			parameters[i] = new CyberLibraryParameter(strings.Get(reader.ReadUInt32()),
				strings.Get(reader.ReadUInt32()));
		return new CyberLibraryFunction(name, returnType, parameters, visibility, (flags & 1) != 0, (flags & 2) != 0,
			runtimeImport, throws, (flags & 4) != 0, implementation);
	}

	private static byte[] WriteNativePayloads(IReadOnlyList<CyberNativePayload> payloads,
		CyberLibraryStringTable strings) {
		var descriptorBytes = checked(4 + payloads.Count * 32);
		var offsets = new long[payloads.Count];
		var cursor = (long)descriptorBytes;
		for (var i = 0; i < payloads.Count; i++) {
			offsets[i] = cursor;
			cursor = checked(cursor + payloads[i].Data.LongLength);
		}
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(checked((uint)payloads.Count));
		for (var i = 0; i < payloads.Count; i++) {
			var payload = payloads[i];
			writer.Write(strings.IndexOf(payload.TargetTriple));
			writer.Write(strings.IndexOf(payload.Format));
			writer.Write(strings.IndexOfNullable(payload.EntryPoint));
			writer.Write(0u);
			writer.Write(checked((ulong)offsets[i]));
			writer.Write(checked((ulong)payload.Data.LongLength));
		}
		foreach (var payload in payloads) writer.Write(payload.Data);
		return stream.ToArray();
	}

	private static void ValidateSymbols(CyberLibrarySymbols symbols, string path) {
		ArgumentNullException.ThrowIfNull(symbols);
		var typeNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var type in symbols.Types) {
			if (string.IsNullOrWhiteSpace(type.Name) || !typeNames.Add(type.Name))
				throw new InvalidDataException($"CYLIB '{path}' contains an empty or duplicate type symbol '{type.Name}'.");
			if (type.Kind is not ("struct" or "ref struct" or "class" or "ref class" or "interface" or "enum" or CyberLibrarySymbolConventions.TypeAliasKind))
				throw new InvalidDataException($"CYLIB '{path}' type '{type.Name}' has unsupported kind '{type.Kind}'.");
			ValidateVisibility(type.Visibility, $"type '{type.Name}'", path);
			if (CyberLibrarySymbolConventions.IsTypeAlias(type)) {
				if (type.TypeParameters.Count != 0 || type.Functions.Count != 0 || type.Variants.Count != 0
					|| type.Fields.Count != 1
					|| !string.Equals(type.Fields[0].Name, CyberLibrarySymbolConventions.TypeAliasTargetFieldName, StringComparison.Ordinal)
					|| string.IsNullOrWhiteSpace(type.Fields[0].Type))
					throw new InvalidDataException($"CYLIB '{path}' type alias '{type.Name}' has invalid target metadata.");
				continue;
			}
			EnsureUnique(type.TypeParameters, $"type parameter in '{type.Name}'", path);
			EnsureUnique(type.Fields.Select(field => field.Name), $"field in '{type.Name}'", path);
			EnsureUniqueFunctionSignatures(type.Functions, $"function in '{type.Name}'", path);
			EnsureUnique(type.Variants.Select(variant => variant.Name), $"variant in '{type.Name}'", path);
			foreach (var field in type.Fields) {
				if (string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.Type))
					throw new InvalidDataException($"CYLIB '{path}' type '{type.Name}' contains an invalid field.");
				ValidateVisibility(field.Visibility, $"field '{type.Name}.{field.Name}'", path);
			}
			foreach (var function in type.Functions)
				ValidateFunction(function, $"{type.Name}.{function.Name}", path);
			foreach (var variant in type.Variants) {
				EnsureUnique(variant.Fields.Select(field => field.Name),
					$"variant field in '{type.Name}.{variant.Name}'", path);
				foreach (var field in variant.Fields)
					if (string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.Type))
						throw new InvalidDataException($"CYLIB '{path}' variant '{type.Name}.{variant.Name}' contains an invalid field.");
			}
		}

		EnsureUniqueFunctionSignatures(symbols.Functions, "top-level function", path);
		foreach (var function in symbols.Functions)
			ValidateFunction(function, function.Name, path);
	}

	private static void ValidateFunction(CyberLibraryFunction function, string qualifiedName, string path) {
		if (string.IsNullOrWhiteSpace(function.Name) || string.IsNullOrWhiteSpace(function.ReturnType))
			throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' has an empty name/return type.");
		ValidateVisibility(function.Visibility, $"function '{qualifiedName}'", path);
		EnsureUnique(function.Parameters.Select(parameter => parameter.Name), $"parameter in '{qualifiedName}'", path);
		foreach (var parameter in function.Parameters)
			if (string.IsNullOrWhiteSpace(parameter.Name) || string.IsNullOrWhiteSpace(parameter.Type))
				throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' contains an invalid parameter.");

		if (function.ImplementationKind is not ("metadata" or "runtime" or "intrinsic" or "portable-source" or "portable-ir" or "native"))
			throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' has unsupported implementation kind '{function.ImplementationKind}'.");
		var requiresBindingName = function.ImplementationKind is "runtime" or "intrinsic";
		if (requiresBindingName != (function.RuntimeImport is not null))
			throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' runtime/intrinsic implementation metadata is inconsistent.");
		if (function.RuntimeImport is { Length: 0 })
			throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' has an empty runtime import name.");
		if (function.Throws is not null && function.Throwable)
			throw new InvalidDataException($"CYLIB '{path}' function '{qualifiedName}' cannot be both typed-throws and open throwable.");
	}

	private static void ValidatePayloadBindings(
		CyberLibrarySymbols symbols,
		CyberLowModule? portableIr,
		IReadOnlyList<CyberNativePayload> nativePayloads,
		string path) {
		var portableFunctions = EnumerateFunctions(symbols)
			.Where(item => string.Equals(item.Function.ImplementationKind, "portable-ir", StringComparison.Ordinal))
			.Select(item => item.QualifiedName)
			.ToArray();
		if (portableFunctions.Length != 0 && portableIr is null)
			throw new InvalidDataException($"CYLIB '{path}' declares portable-ir functions but no IRBC module was supplied.");
		if (portableIr is not null) {
			if (portableIr.EntryFunction != CyberLowModule.NoEntryPoint)
				throw new InvalidDataException($"CYLIB '{path}' portable IR must be a library module with no entry point.");
			ValidatePortableIrBindings(symbols, portableIr, path);
		}

		var nativeFunctions = EnumerateFunctions(symbols)
			.Any(item => string.Equals(item.Function.ImplementationKind, "native", StringComparison.Ordinal));
		if (nativeFunctions && nativePayloads.Count == 0)
			throw new InvalidDataException($"CYLIB '{path}' declares native functions but no NATV payload was supplied.");
		var seenNative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var payload in nativePayloads) {
			if (string.IsNullOrWhiteSpace(payload.TargetTriple) || string.IsNullOrWhiteSpace(payload.Format) ||
				payload.Data is null || payload.Data.Length == 0)
				throw new InvalidDataException($"CYLIB '{path}' contains an invalid native payload.");
			var key = $"{payload.TargetTriple}\0{payload.Format}\0{payload.EntryPoint}";
			if (!seenNative.Add(key))
				throw new InvalidDataException($"CYLIB '{path}' contains duplicate native payload '{payload.TargetTriple}'/'{payload.Format}'.");
		}
	}

	private static void ValidatePortableIrBindings(CyberLibrarySymbols symbols, CyberLowModule module, string path) {
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var function in module.Functions)
			if (!names.Add(function.Name))
				throw new InvalidDataException($"CYLIB '{path}' IRBC contains duplicate function '{function.Name}'.");

		// A semantic signature is mandatory for normal functions. Do not require
		// (display name, semantic parameters) to be globally unique: distinct
		// monomorphizations of generic instance methods can have the same explicit
		// parameter list and differ only in their instantiated receiver/physical name.
		foreach (var function in module.Functions) {
			if (function.DebugInfo is not null && function.DebugInfo.OverloadKey is null)
				throw new InvalidDataException($"CYLIB '{path}' IR function '{function.Name}' is missing its semantic overload key.");
		}

		foreach (var item in EnumerateFunctions(symbols)) {
			if (!string.Equals(item.Function.ImplementationKind, "portable-ir", StringComparison.Ordinal)) continue;
			var member = item.QualifiedName.Contains('.');
			var expectedCount = item.Function.Parameters.Count + (member && !item.Function.IsStatic ? 1 : 0);
			if (!module.Functions.Any(fn =>
				(string.Equals(fn.DebugInfo?.DisplayName, item.QualifiedName, StringComparison.Ordinal)
				 || string.Equals(fn.Name, item.QualifiedName, StringComparison.Ordinal))
				&& fn.ParameterTypes.Length == expectedCount))
				throw new InvalidDataException($"CYLIB '{path}' marks '{item.QualifiedName}' as portable-ir, but IRBC has no matching verified function/signature.");
		}
	}

	private static IEnumerable<(string QualifiedName,
		CyberLibraryFunction Function)> EnumerateFunctions(CyberLibrarySymbols symbols) {
		foreach (var function in symbols.Functions)
			yield return (function.Name, function);
		foreach (var type in symbols.Types)
			foreach (var function in type.Functions)
				yield return ($"{type.Name}.{function.Name}", function);
	}

	private static void EnsureUniqueFunctionSignatures(
		IEnumerable<CyberLibraryFunction> functions,
		string noun,
		string path) {
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var function in functions) {
			if (string.IsNullOrWhiteSpace(function.Name))
				throw new InvalidDataException($"CYLIB '{path}' contains an empty {noun} name.");

			// Overloads are distinct declarations. CYLIB v1 SYMB does not yet persist generic arity
			// or parameter passing mode, so the stable signature identity available in the
			// current binary format is the function name plus the ordered parameter types.
			// Do not include the return type: two declarations that differ only by return type
			// are ambiguous at a call site and must still be rejected as duplicates.
			var signature = BuildFunctionSignatureKey(function);
			if (!seen.Add(signature))
				throw new InvalidDataException(
					$"CYLIB '{path}' contains a duplicate {noun} '{RenderFunctionSignature(function)}'.");
		}
	}

	private static string BuildFunctionSignatureKey(CyberLibraryFunction function) {
		var builder = new StringBuilder(function.Name.Length + 32);
		builder.Append(function.Name).Append('(');
		for (var i = 0; i < function.Parameters.Count; i++) {
			if (i != 0) builder.Append('\u001F');
			builder.Append(function.Parameters[i].Type);
		}
		return builder.Append(')').ToString();
	}

	private static string RenderFunctionSignature(CyberLibraryFunction function) =>
		$"{function.Name}({string.Join(", ", function.Parameters.Select(parameter => parameter.Type))})";

	private static void EnsureUnique(IEnumerable<string> values, string noun, string path) {
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var value in values)
			if (string.IsNullOrWhiteSpace(value) || !seen.Add(value))
				throw new InvalidDataException($"CYLIB '{path}' contains an empty or duplicate {noun} '{value}'.");
	}

	private static void ValidateVisibility(string visibility, string noun, string path) {
		if (visibility is not ("pub" or "priv" or "prot" or "intern" or "public" or "private" or "protected" or "internal"))
			throw new InvalidDataException($"CYLIB '{path}' {noun} has unsupported visibility '{visibility}'.");
	}

	private static void ValidateManifestForWrite(CyberLibraryManifest manifest) {
		if (!string.Equals(manifest.Format, "cyber-library", StringComparison.Ordinal) ||
			manifest.FormatVersion != FormatVersion)
			throw new InvalidDataException($"CYLIB writer requires format='cyber-library' and formatVersion={FormatVersion}.");
		if (!IsNormalizedModuleName(manifest.Module))
			throw new InvalidDataException("CYLIB module name must be a normalized non-empty slash-separated identifier.");
		if (!Version.TryParse(manifest.Version, out _))
			throw new InvalidDataException($"CYLIB module version '{manifest.Version}' is invalid.");
		if (string.IsNullOrWhiteSpace(manifest.RuntimeFramework))
			throw new InvalidDataException("CYLIB runtime framework cannot be empty.");
		if (!Version.TryParse(manifest.MinimumRuntimeVersion, out var minimum))
			throw new InvalidDataException($"CYLIB minimum runtime version '{manifest.MinimumRuntimeVersion}' is invalid.");
		if (manifest.MaximumRuntimeVersionExclusive is { Length: > 0 } maxText) {
			if (!Version.TryParse(maxText, out var maximum))
				throw new InvalidDataException($"CYLIB maximum runtime version '{maxText}' is invalid.");
			if (maximum <= minimum)
				throw new InvalidDataException("CYLIB maximum runtime version must be greater than the minimum runtime version.");
		}
	}

	private static void ValidateDependenciesForWrite(IReadOnlyList<CyberLibraryDependency> dependencies) {
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var dependency in dependencies) {
			if (!IsNormalizedModuleName(dependency.Module))
				throw new InvalidDataException("CYLIB dependency module name is invalid.");
			if (!seen.Add(dependency.Module))
				throw new InvalidDataException($"CYLIB contains duplicate dependency '{dependency.Module}'.");
			if (!Version.TryParse(dependency.MinimumVersion, out var minimum))
				throw new InvalidDataException($"CYLIB dependency '{dependency.Module}' has invalid minimum version '{dependency.MinimumVersion}'.");
			if (dependency.MaximumVersionExclusive is { Length: > 0 } maxText) {
				if (!Version.TryParse(maxText, out var maximum))
					throw new InvalidDataException($"CYLIB dependency '{dependency.Module}' has invalid maximum version '{maxText}'.");
				if (maximum <= minimum)
					throw new InvalidDataException($"CYLIB dependency '{dependency.Module}' has an invalid version range.");
			}
		}
	}

	private static bool IsNormalizedModuleName(string module) {
		if (string.IsNullOrWhiteSpace(module) || module.Contains('\\') || module.StartsWith('/') ||
			module.EndsWith('/')) return false;
		return module.Split('/').All(segment => segment.Length != 0 && segment is not "." and not "..");
	}

	private static void ValidateNoOverlap(string path, IEnumerable<CyberLibrarySection> sections, long dataFloor) {
		var ordered = sections.OrderBy(s => s.Offset).ToArray();
		var previousEnd = dataFloor;
		foreach (var section in ordered) {
			if (section.Offset < dataFloor)
				throw new InvalidDataException($"Cyber library '{path}' section '{section.Tag}' overlaps the header/directory.");
			if (section.Offset < previousEnd)
				throw new InvalidDataException($"Cyber library '{path}' section '{section.Tag}' overlaps another section.");
			previousEnd = checked(section.Offset + section.Size);
		}
	}

	private static SectionReadStream CopySection(Stream file, CyberLibrarySection section) {
		// Keep the section bounded instead of copying it into a second full-size byte[].
		// The binary readers are forward-only, so a light slice stream is sufficient and
		// avoids transient memory spikes for large IR/debug/native sections.
		return new SectionReadStream(file, section.Offset, section.Size, leaveOpen: true);
	}

	private static SectionReadStream OpenSection(string path, CyberLibrarySection section) {
		var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		try {
			return new SectionReadStream(file, section.Offset, section.Size, leaveOpen: false);
		} catch {
			file.Dispose();
			throw;
		}
	}

	private sealed class SectionReadStream : Stream {
		private readonly Stream _baseStream;
		private readonly long _start;
		private readonly long _length;
		private readonly bool _leaveOpen;
		private long _position;

		public SectionReadStream(Stream baseStream, long start, long length, bool leaveOpen) {
			if (!baseStream.CanRead || !baseStream.CanSeek)
				throw new ArgumentException("CYLIB section streams require a readable, seekable base stream.",
					nameof(baseStream));
			if (start < 0 || length < 0 || start > baseStream.Length || length > baseStream.Length - start)
				throw new ArgumentOutOfRangeException(nameof(start), "CYLIB section lies outside the base stream.");
			_baseStream = baseStream;
			_start = start;
			_length = length;
			_leaveOpen = leaveOpen;
			_baseStream.Position = _start;
		}

		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => _length;
		public override long Position {
			get => _position;
			set => Seek(value, SeekOrigin.Begin);
		}

		public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

		public override int Read(Span<byte> buffer) {
			if (_position >= _length || buffer.IsEmpty) return 0;
			var count = (int)Math.Min(buffer.Length, _length - _position);
			EnsureBasePosition();
			var read = _baseStream.Read(buffer[..count]);
			_position += read;
			return read;
		}

		public override int ReadByte() {
			if (_position >= _length) return -1;
			EnsureBasePosition();
			var value = _baseStream.ReadByte();
			if (value >= 0) _position++;
			return value;
		}

		public override long Seek(long offset, SeekOrigin origin) {
			var target = origin switch {
				SeekOrigin.Begin => offset,
				SeekOrigin.Current => checked(_position + offset),
				SeekOrigin.End => checked(_length + offset),
				_ => throw new ArgumentOutOfRangeException(nameof(origin))
			};
			if (target < 0 || target > _length) throw new IOException("Attempted to seek outside a CYLIB section.");
			_position = target;
			EnsureBasePosition();
			return _position;
		}

		public override void Flush() { }
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		protected override void Dispose(bool disposing) {
			if (disposing && !_leaveOpen) _baseStream.Dispose();
			base.Dispose(disposing);
		}

		private void EnsureBasePosition() {
			var absolute = checked(_start + _position);
			if (_baseStream.Position != absolute) _baseStream.Position = absolute;
		}
	}

	private static int ReadCount(BinaryReader reader, string noun, string path) {
		var count = reader.ReadUInt32();
		if (count > MaxItems)
			throw new InvalidDataException($"Cyber library '{path}' has too many {noun} entries ({count}).");
		return checked((int)count);
	}

	private static long Align8(long value) => checked((value + 7) & ~7L);
	private static void PadTo(Stream stream, long position) {
		while (stream.Position < position) stream.WriteByte(0);
		if (stream.Position != position) throw new InvalidOperationException("CYLIB writer section layout is inconsistent.");
	}

	private static void ReadExactly(Stream stream, Span<byte> buffer) {
		var total = 0;
		while (total < buffer.Length) {
			var read = stream.Read(buffer[total..]);
			if (read == 0) throw new EndOfStreamException();
			total += read;
		}
	}

	private static void ReadExactly(Stream stream, byte[] buffer) => ReadExactly(stream, buffer.AsSpan());

	private sealed class CyberLibraryStringTableBuilder {
		private readonly List<string> _values = [];
		private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

		public void Add(string? value) {
			if (value is null) return;
			if (_seen.Add(value)) _values.Add(value);
		}

		public CyberLibraryStringTable Build() => new(_values);
	}
}

internal static class CyberLibraryIrCodec {
	// IRBC v1: persist semantic overload signatures alongside Low ABI types.
	// Pre-public IRBC layouts are not supported.
	private const ushort IrVersion = 1;
	private const ushort MinimumIrVersion = 1;
	private const int MaxItems = 1_000_000;

	public static byte[] Write(CyberLowModule module, CyberLibraryStringTable strings) {
		CyberLowVerifier.Verify(module);
		if (module.Globals.Length != 0)
			throw new InvalidDataException("Portable CYLIB IRBC v1 does not encode module globals. Packaging would discard their backing storage.");
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(IrVersion);
		writer.Write((ushort)0);
		writer.Write(strings.IndexOf(module.Name));
		writer.Write(module.EntryFunction);

		writer.Write(checked((uint)module.Constants.Length));
		foreach (var constant in module.Constants) {
			writer.Write((byte)constant.Type);
			writer.Write(constant.Bits);
		}

		writer.Write(checked((uint)module.Strings.Length));
		foreach (var value in module.Strings) writer.Write(strings.IndexOf(value));

		writer.Write(checked((uint)module.HostImports.Length));
		foreach (var import in module.HostImports) {
			writer.Write(strings.IndexOf(import.Name));
			writer.Write((byte)import.ReturnType);
			writer.Write(checked((uint)import.ParameterTypes.Length));
			foreach (var type in import.ParameterTypes) writer.Write((byte)type);
		}

		writer.Write(checked((uint)module.Functions.Length));
		foreach (var function in module.Functions) {
			if (function.InlineAssembly.Length != 0)
				throw new InvalidDataException($"Portable CYLIB IR cannot serialize target-specific inline asm in function '{function.Name}'. Build/package it as a native CYLIB payload instead.");
			writer.Write(strings.IndexOf(function.Name));
			writer.Write((byte)function.ReturnType);
			var functionFlags = function.IsExported ? (byte)1 : (byte)0;
			functionFlags |= function.ExecutionHint switch {
				CyberLowExecutionHint.PreferJit => (byte)2,
				CyberLowExecutionHint.NoRuntimeJit => (byte)4,
				_ => (byte)0
			};
			writer.Write(functionFlags);
			writer.Write((ushort)0);
			writer.Write(checked((uint)function.ParameterTypes.Length));
			foreach (var type in function.ParameterTypes) writer.Write((byte)type);
			writer.Write(checked((uint)function.ValueTypes.Length));
			foreach (var type in function.ValueTypes) writer.Write((byte)type);
			writer.Write(checked((uint)function.Code.Length));
			foreach (var instruction in function.Code) {
				writer.Write((byte)instruction.Op);
				WriteOperands(writer, instruction);
			}
			// IRBC v1 persists the semantic identity independently from physical
			// (mangled) names. It is needed to link overloads and instance methods.
			writer.Write(strings.IndexOfNullable(function.DebugInfo?.DisplayName));
			writer.Write(strings.IndexOfNullable(function.DebugInfo?.SourcePath));
			writer.Write(strings.IndexOfNullable(function.DebugInfo?.OverloadKey));
		}

		// IRBC v1 keeps reflection metadata with portable code so packaged SDK/game modules
		// preserve Inspector/component/RPC metadata exactly like direct source compilation.
		writer.Write(checked((uint)module.TypeMetadata.Length));
		foreach (var type in module.TypeMetadata) {
			writer.Write(type.Id);
			writer.Write(strings.IndexOf(type.Name));
			writer.Write(strings.IndexOf(type.Kind));
			writer.Write(type.Size);
			writer.Write(type.BaseTypeId);
			writer.Write(type.IsManaged);
			writer.Write(checked((uint)type.Attributes.Length));
			foreach (var attribute in type.Attributes) writer.Write(strings.IndexOf(attribute));
			writer.Write(checked((uint)type.Members.Length));
			foreach (var member in type.Members) {
				writer.Write(member.Id);
				writer.Write(strings.IndexOf(member.Name));
				writer.Write(strings.IndexOf(member.Kind));
				writer.Write(strings.IndexOf(member.Signature));
				writer.Write(member.Offset);
				writer.Write(member.IsPublic);
				writer.Write(checked((uint)member.Attributes.Length));
				foreach (var attribute in member.Attributes) writer.Write(strings.IndexOf(attribute));
			}
		}
		return stream.ToArray();
	}

	public static CyberLowModule Read(Stream stream, CyberLibraryStringTable strings, bool allowDeprecatedOpcodes,
		string path) {
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		var version = reader.ReadUInt16();
		var flags = reader.ReadUInt16();
		if (version < MinimumIrVersion || version > IrVersion)
			throw new InvalidDataException($"Cyber library '{path}' uses unsupported IRBC version {version}; supported versions are {MinimumIrVersion}..{IrVersion}.");
		if (flags != 0)
			throw new InvalidDataException($"Cyber library '{path}' IRBC uses unsupported flags 0x{flags:X4}.");
		var name = strings.Get(reader.ReadUInt32());
		var entryFunction = reader.ReadInt32();

		var constantCount = ReadCount(reader, "IR constant", path);
		var constants = new CyberLowValue[constantCount];
		for (var i = 0; i < constantCount; i++)
			constants[i] = new CyberLowValue(ReadType(reader.ReadByte(), path), reader.ReadUInt64());

		var stringCount = ReadCount(reader, "IR string", path);
		var moduleStrings = new string[stringCount];
		for (var i = 0; i < stringCount; i++) moduleStrings[i] = strings.Get(reader.ReadUInt32());

		var importCount = ReadCount(reader, "IR host import", path);
		var imports = new CyberLowHostImport[importCount];
		for (var i = 0; i < importCount; i++) {
			var importName = strings.Get(reader.ReadUInt32());
			var returnType = ReadType(reader.ReadByte(), path);
			var parameterCount = ReadCount(reader, "IR import parameter", path);
			var parameters = new CyberLowType[parameterCount];
			for (var j = 0; j < parameterCount; j++) parameters[j] = ReadType(reader.ReadByte(), path);
			imports[i] = new CyberLowHostImport(importName, returnType, parameters);
		}

		var functionCount = ReadCount(reader, "IR function", path);
		var functions = new CyberLowFunction[functionCount];
		for (var i = 0; i < functionCount; i++) {
			var functionName = strings.Get(reader.ReadUInt32());
			var returnType = ReadType(reader.ReadByte(), path);
			var functionFlags = reader.ReadByte();
			var reserved = reader.ReadUInt16();
			const int supportedFunctionFlags = 0x07;
			if ((functionFlags & ~supportedFunctionFlags) != 0 || reserved != 0 || (functionFlags & 0x06) == 0x06)
				throw new InvalidDataException($"Cyber library '{path}' IR function '{functionName}' uses unsupported flags/reserved bits.");
			var executionHint = (functionFlags & 0x04) != 0
				? CyberLowExecutionHint.NoRuntimeJit
				: (functionFlags & 0x02) != 0
					? CyberLowExecutionHint.PreferJit
					: CyberLowExecutionHint.Default;
			var parameterCount = ReadCount(reader, "IR function parameter", path);
			var parameterTypes = new CyberLowType[parameterCount];
			for (var j = 0; j < parameterCount; j++) parameterTypes[j] = ReadType(reader.ReadByte(), path);
			var valueCount = ReadCount(reader, "IR value", path);
			var valueTypes = new CyberLowType[valueCount];
			for (var j = 0; j < valueCount; j++) valueTypes[j] = ReadType(reader.ReadByte(), path);
			var instructionCount = ReadCount(reader, "IR instruction", path);
			var code = new CyberLowInstruction[instructionCount];
			for (var j = 0; j < instructionCount; j++)
				code[j] = ReadInstruction(reader, path, allowDeprecatedOpcodes);
			var displayName = strings.GetNullable(reader.ReadUInt32());
			var sourcePath = strings.GetNullable(reader.ReadUInt32());
			var overloadKey = strings.GetNullable(reader.ReadUInt32());
			if (displayName is not null && overloadKey is null)
				throw new InvalidDataException($"CYLIB '{path}' IR function '{functionName}' has no semantic overload signature.");
			var identity = displayName is null ? null : new CyberLowFunctionDebugInfo(
				displayName, sourcePath ?? "cylib://" + name, 0, 0,
				Array.Empty<CyberLowDebugValue>(), Array.Empty<CyberLowSequencePoint>(), overloadKey);
			functions[i] = new CyberLowFunction(functionName, returnType, parameterTypes, valueTypes, code,
				(functionFlags & 1) != 0, debugInfo: identity, executionHint: executionHint);
		}
		CyberLowTypeMetadata[] typeMetadata;
		{
			typeMetadata = new CyberLowTypeMetadata[ReadCount(reader, "IR reflection type", path)];
			for (var i = 0; i < typeMetadata.Length; i++) {
				var typeId = reader.ReadUInt64();
				var typeName = strings.Get(reader.ReadUInt32());
				var typeKind = strings.Get(reader.ReadUInt32());
				var typeSize = reader.ReadInt32();
				var baseTypeId = reader.ReadUInt64();
				var isManaged = reader.ReadBoolean();
				var attributes = new string[ReadCount(reader, "IR reflection type attribute", path)];
				for (var a = 0; a < attributes.Length; a++) attributes[a] = strings.Get(reader.ReadUInt32());
				var members = new CyberLowMemberMetadata[ReadCount(reader, "IR reflection member", path)];
				for (var m = 0; m < members.Length; m++) {
					var memberId = reader.ReadUInt64();
					var memberName = strings.Get(reader.ReadUInt32());
					var memberKind = strings.Get(reader.ReadUInt32());
					var signature = strings.Get(reader.ReadUInt32());
					var offset = reader.ReadInt32();
					var isPublic = reader.ReadBoolean();
					var memberAttributes = new string[ReadCount(reader, "IR reflection member attribute", path)];
					for (var a = 0; a < memberAttributes.Length; a++) memberAttributes[a] = strings.Get(reader.ReadUInt32());
					members[m] = new CyberLowMemberMetadata(memberId, memberName, memberKind, signature, offset,
						isPublic, memberAttributes);
				}
				typeMetadata[i] = new CyberLowTypeMetadata(typeId, typeName, typeKind, typeSize, baseTypeId, isManaged,
					attributes, members);
			}
		}

		if (stream.Position != stream.Length)
			throw new InvalidDataException($"Cyber library '{path}' IRBC section has trailing bytes.");

		var module = new CyberLowModule(name, constants, moduleStrings, imports, functions, entryFunction,
			typeMetadata);
		try {
			CyberLowVerifier.Verify(module);
		} catch (InvalidOperationException ex) {
			throw new InvalidDataException($"Cyber library '{path}' contains invalid portable IR: {ex.Message}", ex);
		}
		return module;
	}

	private static CyberLowInstruction ReadInstruction(BinaryReader reader, string path, bool allowDeprecatedOpcodes) {
		var raw = reader.ReadByte();
		var descriptor = Describe(raw);
		if (descriptor.Status == OpcodeStatus.Unknown)
			throw new InvalidDataException(
				$"Cyber library '{path}' contains unknown IR opcode 0x{raw:X2}. The library requires a newer runtime/toolchain; no fallback is permitted.");
		if (descriptor.Status == OpcodeStatus.Removed)
			throw new InvalidDataException(
				$"Cyber library '{path}' contains removed IR opcode 0x{raw:X2} whose implementation is not available in this runtime.");
		if (descriptor.Status == OpcodeStatus.Deprecated && !allowDeprecatedOpcodes)
			throw new InvalidDataException(
				$"Cyber library '{path}' contains deprecated IR opcode 0x{raw:X2}. Enable explicit deprecated-opcode compatibility to load it.");

		Span<int> operands = stackalloc int[4];
		for (var i = 0; i < descriptor.OperandCount; i++) operands[i] = reader.ReadInt32();
		return new CyberLowInstruction((CyberLowOp)raw, operands[0], operands[1], operands[2], operands[3]);
	}

	private static void WriteOperands(BinaryWriter writer, CyberLowInstruction instruction) {
		var descriptor = Describe((byte)instruction.Op);
		if (descriptor.Status != OpcodeStatus.Active)
			throw new InvalidDataException($"Cannot serialize unsupported/deprecated Cyber Low IR opcode '{instruction.Op}'.");
		if (descriptor.OperandCount > 0) writer.Write(instruction.A);
		if (descriptor.OperandCount > 1) writer.Write(instruction.B);
		if (descriptor.OperandCount > 2) writer.Write(instruction.C);
		if (descriptor.OperandCount > 3) writer.Write(instruction.D);
	}

	private static OpcodeDescriptor Describe(byte raw) {
		if (!Enum.IsDefined(typeof(CyberLowOp), raw)) return new OpcodeDescriptor(OpcodeStatus.Unknown, 0);
		var descriptor = CyberLowOpInfo.Get((CyberLowOp)raw);
		if (!descriptor.Portable) return new OpcodeDescriptor(OpcodeStatus.Removed, descriptor.OperandCount);
		return new OpcodeDescriptor(OpcodeStatus.Active, descriptor.OperandCount);
	}

	private static CyberLowType ReadType(byte raw, string path) {
		if (!Enum.IsDefined(typeof(CyberLowType), raw))
			throw new InvalidDataException($"Cyber library '{path}' contains unknown Low IR type 0x{raw:X2}.");
		return (CyberLowType)raw;
	}

	private static int ReadCount(BinaryReader reader, string noun, string path) {
		var count = reader.ReadUInt32();
		if (count > MaxItems) throw new InvalidDataException($"Cyber library '{path}' has too many {noun} entries ({count}).");
		return checked((int)count);
	}

	private enum OpcodeStatus { Active, Deprecated, Removed, Unknown }
	private readonly record struct OpcodeDescriptor(OpcodeStatus Status, int OperandCount);
}
