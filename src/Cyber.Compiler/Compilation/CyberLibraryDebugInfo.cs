using System.Security.Cryptography;
using System.Text;
using Cyber.Compiler.Lowering;

namespace Cyber.Compiler.Compilation;

public enum CyberLibraryDebugValueKind : byte {
	Parameter = 1,
	Local = 2,
	Catch = 3,
	Pattern = 4
}

public sealed record CyberLibraryDebugValue(
	int ValueId,
	string Name,
	string Type,
	CyberLibraryDebugValueKind Kind,
	int SourceStart,
	int SourceLength);

public sealed record CyberLibrarySequencePoint(int Pc, int SourceStart, int SourceLength);

public sealed record CyberLibraryFunctionDebugInfo(
	string FunctionName,
	string DisplayName,
	string SourcePath,
	int SourceStart,
	int SourceLength,
	IReadOnlyList<CyberLibraryDebugValue> Values,
	IReadOnlyList<CyberLibrarySequencePoint> SequencePoints);

public sealed record CyberLibraryDebugInfo(IReadOnlyList<CyberLibraryFunctionDebugInfo> Functions);

public enum CyberLibraryDebugMode {
	None,
	Embedded,
	Sidecar,
	Both
}

internal static class CyberLibraryDebugCodec {
	private static readonly byte[] Magic = "CYDB"u8.ToArray();
	private const ushort Version = 1;
	private const ushort HeaderSize = 72;
	private const uint EmbeddedFlag = 1;
	private const int HashSize = 32;
	private const int MaxItems = 1_000_000;
	private const int MaxStringBytes = 64 * 1024 * 1024;

	public static CyberLibraryDebugInfo FromModule(CyberLowModule module, string projectDirectory) {
		var root = Path.GetFullPath(projectDirectory + Path.DirectorySeparatorChar);
		var functions = new List<CyberLibraryFunctionDebugInfo>();
		foreach (var function in module.Functions) {
			var source = function.DebugInfo;
			if (source is null) continue;
			var sourcePath = NormalizeSourcePath(root, source.SourcePath);
			var values = source.Values.Select(value => new CyberLibraryDebugValue(
				value.ValueId,
				value.Name,
				value.Type,
				value.Kind switch {
					CyberLowDebugValueKind.Parameter => CyberLibraryDebugValueKind.Parameter,
					CyberLowDebugValueKind.Local => CyberLibraryDebugValueKind.Local,
					CyberLowDebugValueKind.Catch => CyberLibraryDebugValueKind.Catch,
					CyberLowDebugValueKind.Pattern => CyberLibraryDebugValueKind.Pattern,
					_ => throw new InvalidDataException($"Unsupported Low IR debug value kind '{value.Kind}'.")
				},
				value.SourceStart,
				value.SourceLength)).ToArray();
			var points = source.SequencePoints.Select(point => new CyberLibrarySequencePoint(
				point.Pc,
				point.SourceStart,
				point.SourceLength)).ToArray();
			functions.Add(new CyberLibraryFunctionDebugInfo(
				function.Name,
				source.DisplayName,
				sourcePath,
				source.SourceStart,
				source.SourceLength,
				values,
				points));
		}

		var debug = new CyberLibraryDebugInfo(functions);
		Validate(debug, module, "generated debug metadata");
		return debug;
	}

	public static byte[] WriteEmbedded(CyberLibraryDebugInfo debug, CyberLowModule module) {
		Validate(debug, module, "embedded debug metadata");
		return Write(debug, embedded: true, new byte[HashSize]);
	}

	public static void WriteSidecar(string path, CyberLibraryDebugInfo debug, CyberLowModule module, string cylibPath) {
		Validate(debug, module, path);
		var hash = SHA256.HashData(File.ReadAllBytes(cylibPath));
		var bytes = Write(debug, embedded: false, hash);
		var fullPath = Path.GetFullPath(path);
		var directory = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
		File.WriteAllBytes(fullPath, bytes);
	}

	public static CyberLibraryDebugInfo ReadEmbedded(Stream stream, CyberLowModule module, string path)
		=> Read(stream, module, path, expectedTargetHash: null, requireEmbedded: true);

	public static CyberLibraryDebugInfo ReadSidecar(string path, CyberLowModule module, string cylibPath) {
		var fullPath = Path.GetFullPath(path);
		using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
		var expectedHash = SHA256.HashData(File.ReadAllBytes(cylibPath));
		return Read(stream, module, fullPath, expectedHash, requireEmbedded: false);
	}

	private static byte[] Write(CyberLibraryDebugInfo debug, bool embedded, byte[] targetHash) {
		if (targetHash.Length != HashSize) throw new ArgumentException("CYDB target hash must be SHA-256.",
			nameof(targetHash));
		var strings = BuildStrings(debug);
		var stringPayload = WriteStrings(strings);
		var functionPayload = WriteFunctions(debug, strings);
		var stringOffset = HeaderSize;
		var functionOffset = checked(stringOffset + stringPayload.Length);

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		writer.Write(Magic);
		writer.Write(Version);
		writer.Write(HeaderSize);
		writer.Write(embedded ? EmbeddedFlag : 0u);
		writer.Write(targetHash);
		writer.Write(checked((ulong)stringOffset));
		writer.Write(checked((ulong)functionOffset));
		writer.Write(checked((uint)strings.Values.Count));
		writer.Write(checked((uint)debug.Functions.Count));
		writer.Write(0u);
		if (stream.Position != HeaderSize)
			throw new InvalidOperationException($"CYDB header writer produced {stream.Position} bytes instead of {HeaderSize}.");
		writer.Write(stringPayload);
		writer.Write(functionPayload);
		return stream.ToArray();
	}

	private static CyberLibraryDebugInfo Read(
		Stream stream,
		CyberLowModule module,
		string path,
		byte[]? expectedTargetHash,
		bool requireEmbedded) {
		using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
		if (stream.Length < HeaderSize) throw new InvalidDataException($"Cyber debug file '{path}' is truncated.");
		var magic = reader.ReadBytes(4);
		if (!magic.SequenceEqual(Magic)) throw new InvalidDataException($"Cyber debug file '{path}' has invalid magic; expected CYDB.");
		var version = reader.ReadUInt16();
		var headerSize = reader.ReadUInt16();
		var flags = reader.ReadUInt32();
		var targetHash = reader.ReadBytes(HashSize);
		var stringOffset = checked((long)reader.ReadUInt64());
		var functionOffset = checked((long)reader.ReadUInt64());
		var stringCount = checked((int)reader.ReadUInt32());
		var functionCount = checked((int)reader.ReadUInt32());
		var reserved = reader.ReadUInt32();
		if (version != Version || headerSize != HeaderSize)
			throw new InvalidDataException($"Cyber debug file '{path}' uses unsupported CYDB v{version}/header {headerSize}.");
		if ((flags & ~EmbeddedFlag) != 0 || reserved != 0)
			throw new InvalidDataException($"Cyber debug file '{path}' uses unsupported flags/reserved fields.");
		var embedded = (flags & EmbeddedFlag) != 0;
		if (embedded != requireEmbedded)
			throw new InvalidDataException($"Cyber debug payload '{path}' has the wrong embedded/sidecar mode.");
		if (embedded) {
			if (targetHash.Any(value => value != 0))
				throw new InvalidDataException($"Embedded Cyber debug payload '{path}' must not carry a target file hash.");
		} else {
			if (expectedTargetHash is null || !CryptographicOperations.FixedTimeEquals(targetHash, expectedTargetHash))
				throw new InvalidDataException($"Cyber debug sidecar '{path}' does not match the SHA-256 of its CYLIB binary.");
		}
		if (stringCount is < 0 or > MaxItems || functionCount is < 0 or > MaxItems)
			throw new InvalidDataException($"Cyber debug file '{path}' contains an unreasonable item count.");
		if (stringOffset != HeaderSize || functionOffset < stringOffset || functionOffset > stream.Length)
			throw new InvalidDataException($"Cyber debug file '{path}' contains invalid offsets.");

		stream.Position = stringOffset;
		var strings = ReadStrings(reader, stringCount, checked(functionOffset - stringOffset), path);
		stream.Position = functionOffset;
		var functions = new List<CyberLibraryFunctionDebugInfo>(functionCount);
		for (var i = 0; i < functionCount; i++) {
			var functionName = strings.Get(reader.ReadUInt32());
			var displayName = strings.Get(reader.ReadUInt32());
			var sourcePath = strings.Get(reader.ReadUInt32());
			var sourceStart = checked((int)reader.ReadUInt32());
			var sourceLength = checked((int)reader.ReadUInt32());
			var valueCount = ReadCount(reader, "debug value", path);
			var pointCount = ReadCount(reader, "sequence point", path);
			var values = new CyberLibraryDebugValue[valueCount];
			for (var j = 0; j < valueCount; j++) {
				var valueId = reader.ReadInt32();
				var name = strings.Get(reader.ReadUInt32());
				var type = strings.Get(reader.ReadUInt32());
				var kindRaw = reader.ReadByte();
				var valueFlags = reader.ReadByte();
				var valueReserved = reader.ReadUInt16();
				var start = checked((int)reader.ReadUInt32());
				var length = checked((int)reader.ReadUInt32());
				if (!Enum.IsDefined(typeof(CyberLibraryDebugValueKind), kindRaw) || valueFlags != 0 ||
					valueReserved != 0)
					throw new InvalidDataException($"Cyber debug file '{path}' contains invalid value metadata in '{functionName}'.");
				values[j] = new CyberLibraryDebugValue(valueId, name, type, (CyberLibraryDebugValueKind)kindRaw,
					start, length);
			}
			var points = new CyberLibrarySequencePoint[pointCount];
			for (var j = 0; j < pointCount; j++) {
				points[j] = new CyberLibrarySequencePoint(
					checked((int)reader.ReadUInt32()),
					checked((int)reader.ReadUInt32()),
					checked((int)reader.ReadUInt32()));
			}
			functions.Add(new CyberLibraryFunctionDebugInfo(functionName, displayName, sourcePath, sourceStart,
				sourceLength, values, points));
		}
		if (stream.Position != stream.Length)
			throw new InvalidDataException($"Cyber debug file '{path}' has trailing bytes.");
		var debug = new CyberLibraryDebugInfo(functions);
		Validate(debug, module, path);
		return debug;
	}

	public static void Validate(CyberLibraryDebugInfo debug, CyberLowModule module, string path) {
		ArgumentNullException.ThrowIfNull(debug);
		ArgumentNullException.ThrowIfNull(module);
		var functions = module.Functions.ToDictionary(function => function.Name, StringComparer.Ordinal);
		var seenFunctions = new HashSet<string>(StringComparer.Ordinal);
		foreach (var info in debug.Functions) {
			if (!seenFunctions.Add(info.FunctionName))
				throw new InvalidDataException($"Cyber debug metadata '{path}' contains duplicate function '{info.FunctionName}'.");
			if (!functions.TryGetValue(info.FunctionName, out var function))
				throw new InvalidDataException($"Cyber debug metadata '{path}' refers to missing IR function '{info.FunctionName}'.");
			if (string.IsNullOrWhiteSpace(info.DisplayName) || string.IsNullOrWhiteSpace(info.SourcePath))
				throw new InvalidDataException($"Cyber debug metadata '{path}' contains an empty function/source name.");
			ValidateSpan(info.SourceStart, info.SourceLength, info.SourceStart, info.SourceLength, path,
				info.FunctionName, "function");

			var seenValues = new HashSet<int>();
			foreach (var value in info.Values) {
				if (value.ValueId < 0 || value.ValueId >= function.ValueTypes.Length)
					throw new InvalidDataException($"Cyber debug metadata '{path}' valueId {value.ValueId} is outside '{info.FunctionName}' value table ({function.ValueTypes.Length}).");
				if (!seenValues.Add(value.ValueId))
					throw new InvalidDataException($"Cyber debug metadata '{path}' contains duplicate valueId {value.ValueId} in '{info.FunctionName}'.");
				if (string.IsNullOrWhiteSpace(value.Name) || string.IsNullOrWhiteSpace(value.Type))
					throw new InvalidDataException($"Cyber debug metadata '{path}' contains an empty value name/type in '{info.FunctionName}'.");
				ValidateSpan(value.SourceStart, value.SourceLength, info.SourceStart, info.SourceLength, path,
					info.FunctionName, $"value {value.ValueId}");
			}

			var seenPc = new HashSet<int>();
			foreach (var point in info.SequencePoints) {
				if (point.Pc < 0 || point.Pc >= function.Code.Length)
					throw new InvalidDataException($"Cyber debug metadata '{path}' PC {point.Pc} is outside '{info.FunctionName}' code ({function.Code.Length}).");
				if (!seenPc.Add(point.Pc))
					throw new InvalidDataException($"Cyber debug metadata '{path}' contains duplicate sequence point PC {point.Pc} in '{info.FunctionName}'.");
				ValidateSpan(point.SourceStart, point.SourceLength, info.SourceStart, info.SourceLength, path,
					info.FunctionName, $"PC {point.Pc}");
			}
		}
	}

	private static void ValidateSpan(int start, int length, int functionStart, int functionLength, string path,
		string functionName, string label) {
		if (start < 0 || length < 0)
			throw new InvalidDataException($"Cyber debug metadata '{path}' contains negative {label} span in '{functionName}'.");
		var end = checked((long)start + length);
		var functionEnd = checked((long)functionStart + functionLength);
		if (start < functionStart || end > functionEnd)
			throw new InvalidDataException($"Cyber debug metadata '{path}' {label} span [{start}..{end}) is outside function '{functionName}' span [{functionStart}..{functionEnd}).");
	}

	private static string NormalizeSourcePath(string projectRoot, string sourcePath) {
		if (sourcePath.StartsWith("cylib://", StringComparison.Ordinal)) return sourcePath;
		var full = Path.GetFullPath(sourcePath);
		var relative = Path.GetRelativePath(projectRoot, full).Replace('\\', '/');
		if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
			return Path.GetFileName(full);
		return relative;
	}

	private static CyberLibraryStringTable BuildStrings(CyberLibraryDebugInfo debug) {
		var values = new List<string>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		void Add(string value) {
			if (seen.Add(value)) values.Add(value);
		}
		foreach (var function in debug.Functions) {
			Add(function.FunctionName);
			Add(function.DisplayName);
			Add(function.SourcePath);
			foreach (var value in function.Values) {
				Add(value.Name);
				Add(value.Type);
			}
		}
		return new CyberLibraryStringTable(values);
	}

	private static byte[] WriteStrings(CyberLibraryStringTable strings) {
		var utf8 = new UTF8Encoding(false, true);
		var encoded = strings.Values.Select(utf8.GetBytes).ToArray();
		var dataSize = encoded.Sum(value => value.Length);
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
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

	private static CyberLibraryStringTable ReadStrings(BinaryReader reader, int stringCount, long sectionSize,
		string path) {
		var start = reader.BaseStream.Position;
		if (sectionSize < 4L + (long)(stringCount + 1) * 4L)
			throw new InvalidDataException($"Cyber debug file '{path}' has a truncated string table.");
		var dataSize = checked((int)reader.ReadUInt32());
		if (dataSize < 0 || dataSize > MaxStringBytes)
			throw new InvalidDataException($"Cyber debug file '{path}' has an unreasonable string table size.");
		var offsets = new uint[stringCount + 1];
		for (var i = 0; i < offsets.Length; i++) offsets[i] = reader.ReadUInt32();
		if (offsets[0] != 0 || offsets[^1] != dataSize)
			throw new InvalidDataException($"Cyber debug file '{path}' has invalid string offsets.");
		for (var i = 1; i < offsets.Length; i++)
			if (offsets[i] < offsets[i - 1])
				throw new InvalidDataException($"Cyber debug file '{path}' has non-monotonic string offsets.");
		if (reader.BaseStream.Position - start + dataSize != sectionSize)
			throw new InvalidDataException($"Cyber debug file '{path}' string table size does not match its offset table.");
		var data = reader.ReadBytes(dataSize);
		if (data.Length != dataSize) throw new EndOfStreamException();
		var utf8 = new UTF8Encoding(false, true);
		var values = new string[stringCount];
		for (var i = 0; i < stringCount; i++)
			values[i] = utf8.GetString(data, checked((int)offsets[i]), checked((int)(offsets[i + 1] - offsets[i])));
		return new CyberLibraryStringTable(values);
	}

	private static byte[] WriteFunctions(CyberLibraryDebugInfo debug, CyberLibraryStringTable strings) {
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		foreach (var function in debug.Functions) {
			writer.Write(strings.IndexOf(function.FunctionName));
			writer.Write(strings.IndexOf(function.DisplayName));
			writer.Write(strings.IndexOf(function.SourcePath));
			writer.Write(checked((uint)function.SourceStart));
			writer.Write(checked((uint)function.SourceLength));
			writer.Write(checked((uint)function.Values.Count));
			writer.Write(checked((uint)function.SequencePoints.Count));
			foreach (var value in function.Values) {
				writer.Write(value.ValueId);
				writer.Write(strings.IndexOf(value.Name));
				writer.Write(strings.IndexOf(value.Type));
				writer.Write((byte)value.Kind);
				writer.Write((byte)0);
				writer.Write((ushort)0);
				writer.Write(checked((uint)value.SourceStart));
				writer.Write(checked((uint)value.SourceLength));
			}
			foreach (var point in function.SequencePoints) {
				writer.Write(checked((uint)point.Pc));
				writer.Write(checked((uint)point.SourceStart));
				writer.Write(checked((uint)point.SourceLength));
			}
		}
		return stream.ToArray();
	}

	private static int ReadCount(BinaryReader reader, string kind, string path) {
		var raw = reader.ReadUInt32();
		if (raw > MaxItems) throw new InvalidDataException($"Cyber debug file '{path}' contains too many {kind}s ({raw}).");
		return checked((int)raw);
	}
}
