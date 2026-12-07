using System.Globalization;
using System.Text;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Backends.Llvm;

public sealed record CyberLlvmCompilationUnit(
	string Key,
	string SourcePath,
	IReadOnlyList<int> FunctionIndices,
	string LlvmIr);

/// <summary>
/// Emits LLVM IR only from backend-neutral Cyber Low IR. The emitter consumes a
/// real control-flow graph, keeps sequential block-local reassignments and
/// dominating single-definition values in SSA, and uses stack slots only for
/// genuine cross-block mutable/merge state. Physical register
/// allocation and instruction selection remain LLVM responsibilities.
/// </summary>
public static class LlvmBackend {
	public static string Emit(CyberProject project, CyberLowModule module) {
		if (!project.Target.IsNativeLlvm)
			throw new InvalidOperationException("LLVM backend requires target.runtime='native' and target.backend='llvm'.");

		var pointerBits = CyberTargetDataModel.PointerBits(project.Target);
		return new Emitter(project, module, pointerBits).EmitModule();
	}

	/// <summary>
	/// Emits independent LLVM translation units grouped by original Cyber source file.
	/// The semantic/Low-IR pass remains project-wide for correctness, but clang codegen is
	/// incremental at source-file granularity: an unchanged unit hashes to the same object
	/// and is not recompiled. Non-exported Cyber functions receive linkable generated names
	/// between units instead of LLVM internal linkage.
	/// </summary>
	public static IReadOnlyList<CyberLlvmCompilationUnit> EmitUnits(CyberProject project, CyberLowModule module) {
		if (!project.Target.IsNativeLlvm)
			throw new InvalidOperationException("LLVM backend requires target.runtime='native' and target.backend='llvm'.");
		var pointerBits = CyberTargetDataModel.PointerBits(project.Target);
		if (module.Functions.Length == 0) {
			if (module.Globals.Length == 0) return Array.Empty<CyberLlvmCompilationUnit>();
			// A global-only module still needs an object file; otherwise all of its
			// native storage disappears when incremental compilation is enabled.
			var ir = new Emitter(project, module, pointerBits).EmitModule();
			return [new CyberLlvmCompilationUnit("globals", project.RootSource, Array.Empty<int>(), ir)];
		}

		var groups = Enumerable.Range(0, module.Functions.Length)
			.GroupBy(index => module.Functions[index].DebugInfo?.SourcePath ?? "generated://module", CyberPath.Comparer)
			.OrderBy(group => group.Key, CyberPath.Comparer)
			.ToArray();
		var result = new List<CyberLlvmCompilationUnit>(groups.Length);
		foreach (var group in groups) {
			var indices = group.OrderBy(index => index).ToArray();
			var selected = indices.ToHashSet();
			var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(group.Key)))[..12].ToLowerInvariant();
			var ir = new Emitter(project, module, pointerBits, selected, splitMode: true,
				unitSourcePath: group.Key).EmitModule();
			result.Add(new CyberLlvmCompilationUnit(key, group.Key, indices, ir));
		}
		return result;
	}

	private static bool IsWindowsTarget(CyberTargetOptions target) {
		if (!string.IsNullOrWhiteSpace(target.Triple)) {
			var triple = target.Triple!.ToLowerInvariant();
			return triple.Contains("windows", StringComparison.Ordinal)
				|| triple.Contains("win32", StringComparison.Ordinal)
				|| triple.Contains("mingw", StringComparison.Ordinal)
				|| triple.Contains("msvc", StringComparison.Ordinal);
		}
		return OperatingSystem.IsWindows();
	}

	private static bool UsesCodeViewDebug(CyberTargetOptions target) {
		if (!IsWindowsTarget(target)) return false;
		var triple = target.Triple?.ToLowerInvariant();
		return triple is null || (!triple.Contains("mingw", StringComparison.Ordinal) && !triple.Contains("windows-gnu",
			StringComparison.Ordinal));
	}


	private enum ValueStorageKind : byte {
		Slot,
		Parameter,
		BlockSsa,
		FunctionSsa
	}

	private sealed class Emitter {
		private readonly CyberProject _project;
		private readonly CyberLowModule _module;
		private readonly int _pointerBits;
		private readonly IReadOnlySet<int>? _selectedFunctions;
		private readonly bool _splitMode;
		private readonly string? _unitSourcePath;
		private readonly StringBuilder _text = new();
		private readonly bool _usesAlloc;
		private readonly bool _usesFree;
		private readonly bool _usesMemCopy;
		private readonly bool _usesMemSet;
		private readonly bool _usesTrap;
		private readonly bool _usesStringLiteral;
		private readonly bool _usesCStringLiteral;
		private readonly bool _emitDebugInfo;
		private readonly List<string> _debugMetadata = [];
		private readonly Dictionary<string, int> _debugFileIds = new(CyberPath.Comparer);
		private readonly Dictionary<CyberLowType, int> _debugTypeIds = [];
		private readonly Dictionary<string, (string Text, int[] LineStarts)> _debugSources = new(CyberPath.Comparer);
		private readonly Dictionary<int, int> _currentDebugVariableIds = [];
		private readonly Dictionary<int, int> _currentDebugLocations = [];
		private int _debugEmptyNode = -1;
		private int _debugCompileUnit = -1;
		private int _debugInfoVersionFlag = -1;
		private int _debugFormatFlag = -1;
		private int _debugIdent = -1;
		private int _currentDebugSubprogram = -1;
		private int? _activeDebugLocation;

		private CyberLowFunction? _function;
		private CyberLowControlFlowGraph? _cfg;
		private ValueStorageKind[] _storage = [];
		private readonly Dictionary<int, string> _blockSsa = [];
		private readonly Dictionary<int, string> _functionSsa = [];
		// GEP is pure for SSA pointer/offset operands. Reuse identical address
		// calculations within one basic block instead of emitting the same
		// getelementptr repeatedly. The cache is reset at block boundaries.
		private readonly Dictionary<(string Base, string Offset), string> _gepCache = [];
		// Conservative same-basic-block memory value forwarding. The cache is
		// invalidated by every operation that may mutate/alias memory. This lets
		// obvious field stores feed subsequent loads directly without relying on
		// a later LLVM optimization pass, while staying safe around FFI calls.
		private readonly Dictionary<string, (CyberLowType Type,
			string Value)> _memoryValueCache = new(StringComparer.Ordinal);
		private readonly Dictionary<string, string> _nativeDeclarations = new(StringComparer.Ordinal);

		public Emitter(
			CyberProject project,
			CyberLowModule module,
			int pointerBits,
			IReadOnlySet<int>? selectedFunctions = null,
			bool splitMode = false,
			string? unitSourcePath = null) {
			_project = project;
			_module = module;
			_pointerBits = pointerBits;
			_selectedFunctions = selectedFunctions;
			_splitMode = splitMode;
			_unitSourcePath = unitSourcePath;
			_usesAlloc = HasOp(CyberLowOp.Alloc) || HasOp(CyberLowOp.ManagedAlloc);
			_usesFree = HasOp(CyberLowOp.Free);
			_usesMemCopy = HasOp(CyberLowOp.MemCopy);
			_usesMemSet = HasOp(CyberLowOp.MemSet);
			_usesTrap = HasOp(CyberLowOp.Trap);
			_usesStringLiteral = HasOp(CyberLowOp.StringLiteral);
			_usesCStringLiteral = HasOp(CyberLowOp.CStringLiteral);
			_emitDebugInfo = project.Optimization == CyberOptimizationLevel.Debug
				&& SelectedFunctionPairs().Any(pair => pair.Function.DebugInfo is not null);
		}

		private bool UsesDirectNativeMain {
			get {
				if (_project.OutputType != CyberOutputType.Executable ||
					_module.EntryFunction == CyberLowModule.NoEntryPoint)
					return false;
				var entry = _module.Functions[_module.EntryFunction];
				// The current native runtime has no initialization contract yet. A parameterless
				// i32 Cyber main is ABI-compatible with the platform C main and can be emitted
				// directly. The wrapper remains available for void/main(args)/future runtime init.
				return entry.ParameterTypes.Length == 0 && entry.ReturnType == CyberLowType.I32;
			}
		}

		public string EmitModule() {
			Line("; Cyber LLVM backend - generated from Cyber Low IR");
			Line("; High-level Cyber semantics are intentionally absent below this boundary.");
			Line("; CFG/basic-block formation is completed before LLVM emission.");
			Line($"; Module: {_module.Name}");
			var moduleSource = _unitSourcePath ?? (_emitDebugInfo ? _project.RootSource : _module.Name);
			Line($"source_filename = \"{EscapeString(moduleSource)}\"");
			if (!string.IsNullOrWhiteSpace(_project.Target.Triple))
				Line($"target triple = \"{EscapeString(_project.Target.Triple!)}\"");
			Line();

			if (_emitDebugInfo)
				InitializeDebugMetadata();

			if (_usesTrap) Line("declare void @llvm.trap() cold noreturn nounwind");
			// Freestanding hooks are explicit Cyber-exported symbols. They can be
			// defined inside this unit or resolved at link time; no libc is required.
			var hooks = MemoryHooks;
			if (_usesAlloc) DeclareHookIfExternal(hooks.Alloc, $"ptr ({PointerIntType()})");
			if (_usesFree) DeclareHookIfExternal(hooks.Free, "void (ptr)");
			if (_usesMemCopy) DeclareHookIfExternal(hooks.Copy, $"ptr (ptr, ptr, {PointerIntType()})");
			if (_usesMemSet) DeclareHookIfExternal(hooks.Set, $"ptr (ptr, i32, {PointerIntType()})");
			if (_emitDebugInfo) {
				Line("declare void @llvm.dbg.declare(metadata, metadata, metadata)");
				Line("declare void @llvm.dbg.value(metadata, metadata, metadata)");
			}
			EmitNativeImportDeclarations();
			EmitModuleGlobals();
			if (_usesTrap || _usesAlloc || _usesFree || _usesMemCopy || _usesMemSet) Line();
			if (_usesStringLiteral) {
				EmitStringLiteralGlobals();
				Line();
			}
			if (_usesCStringLiteral) {
				EmitCStringLiteralGlobals();
				Line();
			}

			if (_splitMode) {
				foreach (var (index, function) in AllFunctionPairs().Where(pair => !IsSelected(pair.Index))) {
					var parameters = string.Join(", ", function.ParameterTypes.Select(Type));
					Line($"declare {Type(function.ReturnType)} {FunctionSymbol(index)}({parameters})");
				}
				if (_module.Functions.Length != (_selectedFunctions?.Count ?? _module.Functions.Length)) Line();
			}

			foreach (var (i, function) in SelectedFunctionPairs()) {
				EmitFunction(i, function);
				Line();
			}

			if (_project.OutputType == CyberOutputType.Executable
				&& !UsesDirectNativeMain
				&& (_selectedFunctions is null || _selectedFunctions.Contains(_module.EntryFunction))) {
				EmitNativeMainWrapper();
				Line();
			}

			if (_emitDebugInfo)
				EmitDebugMetadata();

			return _text.ToString();
		}

		private void EmitModuleGlobals() {
			// One definition across split object files, declarations in all other units.
			// Function index 0 belongs to exactly one split group and therefore is a
			// deterministic global owner even if the declaring source has no functions.
			var definesGlobals = !_splitMode || _selectedFunctions?.Contains(0) == true;
			for (var i = 0; i < _module.Globals.Length; i++) {
				var global = _module.Globals[i];
				var aggregate = global.StorageBytes > 0;
				var type = aggregate ? $"[{global.StorageBytes} x i8]" : Type(global.InitialValue.Type);
				var symbol = "@__cyber_global_" + i.ToString(CultureInfo.InvariantCulture);
				var placement = global.NativePlacement;
				if (!aggregate && placement?.Alignment is > 0 &&
					placement.Alignment < Alignment(global.InitialValue.Type))
					throw new InvalidOperationException($"Global '{global.Name}' requests alignment smaller than its natural scalar alignment.");
				var tls = placement?.ThreadLocal == true ? "thread_local " : string.Empty;
				var storage = global.Mutable ? "global" : "constant";
				var section = placement?.Section is { } sectionName
					? $", section \"{EscapeString(sectionName)}\"" : string.Empty;
				var globalAlignment = Math.Max(placement?.Alignment ?? 0, global.StorageAlignment);
				var alignment = globalAlignment > 0 ? $", align {globalAlignment}" : string.Empty;
				if (definesGlobals) {
					// Aggregate globals use byte-exact storage. A zero initializer
					// remains compact even for large inline arrays.
					var initializer = !aggregate ? Constant(global.InitialValue)
						: global.InitialBytes is not { } data || data.All(b => b == 0)
							? "zeroinitializer"
							: "c\"" + string.Concat(data.Select(b => $"\\{b:X2}")) + "\"";
					Line($"{symbol} = {tls}{storage} {type} {initializer}{section}{alignment}");
				} else
					Line($"{symbol} = external {tls}{storage} {type}");
			}
			if (_module.Globals.Length > 0) Line();
		}

		private CyberMemoryHooks MemoryHooks => _project.Link.Memory
			?? (_project.Target.Freestanding ? CyberMemoryHooks.Freestanding : CyberMemoryHooks.Hosted);

		private void DeclareHookIfExternal(string symbol, string signature) {
			if (_nativeDeclarations.TryGetValue(symbol, out var earlier)) {
				if (!string.Equals(earlier, signature, StringComparison.Ordinal))
					throw new InvalidOperationException($"Memory hook '{symbol}' has conflicting LLVM signatures.");
				return;
			}
			_nativeDeclarations.Add(symbol, signature);
			// A split unit may refer to a hook implemented by another unit.
			var definition = SelectedFunctionPairs().Select(pair => pair.Function).FirstOrDefault(function =>
				function.IsExported && string.Equals(function.Name, symbol, StringComparison.Ordinal));
			if (definition is not null) {
				var actualSignature = $"{Type(definition.ReturnType)} ({string.Join(", ", definition.ParameterTypes.Select(Type))})";
				if (!string.Equals(signature, actualSignature, StringComparison.Ordinal))
					throw new InvalidOperationException($"Exported memory hook '{symbol}' must have ABI '{signature}', but Cyber exports '{actualSignature}'.");
			} else {
				var openParen = signature.IndexOf('(');
				var resultType = signature[..openParen].Trim();
				var parameters = signature[(openParen + 1)..^1];
				Line($"declare {resultType} {ExternalSymbol(symbol)}({parameters})");
			}
		}

		private void EmitNativeImportDeclarations() {
			var declarationsBySymbol = _nativeDeclarations;
			foreach (var import in _module.HostImports.Where(i => i.Name.StartsWith("native.c:",
				StringComparison.Ordinal))) {
				var symbol = import.Name["native.c:".Length..];
				var parameters = string.Join(", ", import.ParameterTypes.Select(Type));
				var signature = $"{Type(import.ReturnType)} ({parameters})";

				if (declarationsBySymbol.TryGetValue(symbol, out var existingSignature)) {
					if (!string.Equals(existingSignature, signature, StringComparison.Ordinal))
						throw new InvalidOperationException(
							$"Native symbol '{symbol}' is imported with conflicting LLVM ABI signatures: '{existingSignature}' and '{signature}'.");
					continue;
				}

				declarationsBySymbol.Add(symbol, signature);
				Line($"declare {Type(import.ReturnType)} {ExternalSymbol(symbol)}({parameters})");
			}
		}

		private void EmitFunction(int functionIndex, CyberLowFunction function) {
			_function = function;
			_cfg = CyberLowControlFlowGraph.Build(function);
			_storage = AnalyzeStorage(function, _cfg);
			_blockSsa.Clear();
			_functionSsa.Clear();
			_gepCache.Clear();
			_memoryValueCache.Clear();

			var directMain = UsesDirectNativeMain && functionIndex == _module.EntryFunction;
			var linkage = directMain || function.IsExported || _splitMode ? string.Empty : "internal ";
			var exportStorage = function.IsExported
				&& _project.OutputType == CyberOutputType.Library
				&& _project.Target.NativeLibraryKind == CyberNativeLibraryKind.Shared
				&& IsWindowsTarget(_project.Target)
					? "dllexport "
					: string.Empty;
			var parameters = string.Join(", ", function.ParameterTypes.Select((type, i) => $"{Type(type)} %arg{i}"));
			_currentDebugSubprogram = _emitDebugInfo && function.DebugInfo is not null
				? CreateDebugSubprogram(functionIndex, function)
				: -1;
			PrepareFunctionDebugMaps(function);
			var debugAttachment = _currentDebugSubprogram >= 0 ? $" !dbg !{_currentDebugSubprogram}" : string.Empty;
			Line($"; Cyber function: {EscapeComment(function.Name)}");
			var placement = function.NativePlacement;
			var section = placement?.Section is { } sectionName
				? $" section \"{EscapeString(sectionName)}\"" : string.Empty;
			var alignment = placement?.Alignment is > 0 ? $" align {placement.Alignment}" : string.Empty;
			Line($"define {linkage}{exportStorage}{Type(function.ReturnType)} {FunctionSymbol(functionIndex)}({parameters}){section}{alignment}{debugAttachment} {{");

			if (function.Code.Length == 0) {
				Line("entry:");
				if (function.ReturnType == CyberLowType.Void) Line("  ret void");
				else Line("  unreachable");
				Line("}");
				ResetFunctionState();
				return;
			}

			var emittedAny = false;
			foreach (var block in _cfg.Blocks) {
				if (!_cfg.Reachable[block.Id])
					continue;

				emittedAny = true;
				_blockSsa.Clear();
				// A cached SSA address/value must dominate its use. Restrict CSE and
				// memory forwarding to one emitted basic block; this avoids reusing
				// an address first materialized only in a sibling/predecessor path.
				_gepCache.Clear();
				_memoryValueCache.Clear();
				Line(block.Id == 0 ? "entry:" : $"bb{block.Id}:");

				if (block.Id == 0) {
					for (var valueId = 0; valueId < function.ValueTypes.Length; valueId++) {
						if (_storage[valueId] != ValueStorageKind.Slot) continue;
						var type = function.ValueTypes[valueId];
						Line($"  {Slot(valueId)} = alloca {Type(type)}, align {Alignment(type)}");
					}

					for (var i = 0; i < function.ParameterTypes.Length; i++) {
						if (_storage[i] == ValueStorageKind.Slot)
							Line($"  store {Type(function.ParameterTypes[i])} %arg{i}, ptr {Slot(i)}, align {Alignment(function.ParameterTypes[i])}");
					}

					EmitDebugVariableBindings(functionIndex, function);
				}

				var terminated = false;
				for (var pc = block.Start; pc < block.EndExclusive; pc++) {
					var instruction = function.Code[pc];
					if (instruction.Op == CyberLowOp.Nop)
						continue;
					_activeDebugLocation = DebugLocationForPc(pc);
					terminated = EmitInstruction(functionIndex, function, pc, instruction);
					_activeDebugLocation = null;
					if (terminated)
						break;
				}

				_activeDebugLocation = null;
				if (!terminated) {
					if (block.Successors.Length == 1) {
						Line($"  br label %{BlockLabel(block.Successors[0])}");
					} else if (block.Successors.Length == 0) {
						if (function.ReturnType == CyberLowType.Void) Line("  ret void");
						else Line("  unreachable");
					} else {
						throw new InvalidOperationException($"Low IR block {function.Name}:bb{block.Id} has {block.Successors.Length} implicit successors.");
					}
				}
			}

			if (!emittedAny) {
				Line("entry:");
				if (function.ReturnType == CyberLowType.Void) Line("  ret void");
				else Line("  unreachable");
			}

			Line("}");
			ResetFunctionState();
		}

		private void ResetFunctionState() {
			_function = null;
			_cfg = null;
			_storage = [];
			_blockSsa.Clear();
			_functionSsa.Clear();
			_gepCache.Clear();
			_memoryValueCache.Clear();
			_currentDebugVariableIds.Clear();
			_currentDebugLocations.Clear();
			_currentDebugSubprogram = -1;
			_activeDebugLocation = null;
		}

		private bool EmitInstruction(int functionIndex, CyberLowFunction function, int pc,
			CyberLowInstruction instruction) {
			switch (instruction.Op) {
				case CyberLowOp.Nop:
					return false;

				case CyberLowOp.Const:
				{
					var dstType = ValueType(function, instruction.A);
					var constant = _module.Constants[instruction.B];
					if (constant.Type != dstType)
						throw new InvalidOperationException($"Constant type mismatch at {function.Name}:pc{pc}.");
					Write(instruction.A, dstType, Constant(constant));
					return false;
				}

				case CyberLowOp.Move:
				{
					var dstType = ValueType(function, instruction.A);
					var srcType = ValueType(function, instruction.B);
					RequireSame(dstType, srcType, function, pc);
					Write(instruction.A, dstType, Read(instruction.B, $"i{pc}.move"));
					return false;
				}

				case CyberLowOp.Add:
				case CyberLowOp.Sub:
				case CyberLowOp.Mul:
				case CyberLowOp.Div:
				case CyberLowOp.Rem:
				case CyberLowOp.BitAnd:
				case CyberLowOp.BitOr:
				case CyberLowOp.BitXor:
				case CyberLowOp.Shl:
				case CyberLowOp.Shr:
					EmitBinary(function, pc, instruction);
					return false;

				case CyberLowOp.Neg:
					EmitNeg(function, pc, instruction);
					return false;

				case CyberLowOp.CmpEq:
				case CyberLowOp.CmpNe:
				case CyberLowOp.CmpLt:
				case CyberLowOp.CmpLe:
				case CyberLowOp.CmpGt:
				case CyberLowOp.CmpGe:
					EmitCompare(function, pc, instruction);
					return false;

				case CyberLowOp.Convert:
					EmitConvert(function, pc, instruction);
					return false;

				case CyberLowOp.Jump:
					Line($"  br label %{TargetLabel(instruction.A)}");
					return true;

				case CyberLowOp.Branch:
				{
					var conditionType = ValueType(function, instruction.A);
					if (conditionType != CyberLowType.Bool)
						throw new InvalidOperationException($"Branch condition at {function.Name}:pc{pc} is {conditionType}, expected bool.");
					var condition = Read(instruction.A, $"i{pc}.cond");
					if (condition is "true" or "1")
						Line($"  br label %{TargetLabel(instruction.B)}");
					else if (condition is "false" or "0")
						Line($"  br label %{TargetLabel(instruction.C)}");
					else
						Line($"  br i1 {condition}, label %{TargetLabel(instruction.B)}, label %{TargetLabel(instruction.C)}");
					return true;
				}

				case CyberLowOp.Call:
					EmitCall(function, pc, instruction);
					InvalidateMemoryValueCache();
					return false;

				case CyberLowOp.CallHost:
					EmitHostCall(function, pc, instruction);
					InvalidateMemoryValueCache();
					return false;

				case CyberLowOp.CallIndirect:
					EmitIndirectCall(function, pc, instruction);
					InvalidateMemoryValueCache();
					return false;

				case CyberLowOp.GlobalAddress:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr
						|| (uint)instruction.B >= (uint)_module.Globals.Length)
						throw new InvalidOperationException($"Invalid global address at {function.Name}:pc{pc}.");
					Write(instruction.A, CyberLowType.Ptr,
						"@__cyber_global_" + instruction.B.ToString(CultureInfo.InvariantCulture));
					return false;
				}

				case CyberLowOp.FunctionAddress:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"FunctionAddress destination at {function.Name}:pc{pc} must be ptr.");
					if ((uint)instruction.B >= (uint)_module.Functions.Length)
						throw new InvalidOperationException($"FunctionAddress target {instruction.B} at {function.Name}:pc{pc} is invalid.");
					Write(instruction.A, CyberLowType.Ptr, FunctionSymbol(instruction.B));
					return false;
				}

				case CyberLowOp.Return:
					if (function.ReturnType == CyberLowType.Void) {
						Line("  ret void");
					} else {
						if (instruction.A < 0)
							throw new InvalidOperationException($"Non-void function '{function.Name}' returns without a value at pc{pc}.");
						var valueType = ValueType(function, instruction.A);
						RequireSame(function.ReturnType, valueType, function, pc);
						Line($"  ret {Type(function.ReturnType)} {Read(instruction.A, $"i{pc}.ret")}");
					}
					return true;

				case CyberLowOp.StringLiteral:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"StringLiteral destination at {function.Name}:pc{pc} must be ptr.");
					if ((uint)instruction.B >= (uint)_module.Strings.Length)
						throw new InvalidOperationException($"StringLiteral index {instruction.B} at {function.Name}:pc{pc} is invalid.");
					Write(instruction.A, CyberLowType.Ptr, StringObjectSymbol(instruction.B));
					return false;
				}

				case CyberLowOp.CStringLiteral:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"CStringLiteral destination at {function.Name}:pc{pc} must be ptr.");
					if ((uint)instruction.B >= (uint)_module.Strings.Length)
						throw new InvalidOperationException($"CStringLiteral index {instruction.B} at {function.Name}:pc{pc} is invalid.");
					Write(instruction.A, CyberLowType.Ptr, CStringDataSymbol(instruction.B));
					return false;
				}

				case CyberLowOp.Alloc:
				case CyberLowOp.ManagedAlloc:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"alloc destination at {function.Name}:pc{pc} must be ptr.");
					var sizeType = ValueType(function, instruction.B);
					if (!IsInteger(sizeType))
						throw new InvalidOperationException($"alloc size at {function.Name}:pc{pc} must be integer.");
					var size = Read(instruction.B, $"i{pc}.alloc.size");
					size = CastIntegerToPointerWidth(size, sizeType, $"i{pc}.alloc.size.cast");
					var result = Temp($"i{pc}.alloc");
					Line($"  {result} = call ptr {ExternalSymbol(MemoryHooks.Alloc)}({PointerIntType()} {size})");
					Write(instruction.A, CyberLowType.Ptr, result);
					return false;
				}

				case CyberLowOp.StackAlloc:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"stackalloc destination at {function.Name}:pc{pc} must be ptr.");
					var sizeType = ValueType(function, instruction.B);
					if (!IsInteger(sizeType))
						throw new InvalidOperationException($"stackalloc size at {function.Name}:pc{pc} must be integer.");
					var size = Read(instruction.B, $"i{pc}.stackalloc.size");
					size = CastIntegerToPointerWidth(size, sizeType, $"i{pc}.stackalloc.size.cast");
					var result = Temp($"i{pc}.stackalloc");
					Line($"  {result} = alloca i8, {PointerIntType()} {size}, align 8");
					Write(instruction.A, CyberLowType.Ptr, result);
					return false;
				}

				case CyberLowOp.Free:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"free operand at {function.Name}:pc{pc} must be ptr.");
					Line($"  call void {ExternalSymbol(MemoryHooks.Free)}(ptr {Read(instruction.A, $"i{pc}.free")})");
					InvalidateMemoryValueCache();
					return false;
				}

				case CyberLowOp.PtrAdd:
				{
					if (ValueType(function, instruction.B) != CyberLowType.Ptr || ValueType(function,
						instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"ptradd values at {function.Name}:pc{pc} must use ptr base/destination.");
					var offsetType = ValueType(function, instruction.C);
					if (!IsInteger(offsetType))
						throw new InvalidOperationException($"ptradd offset at {function.Name}:pc{pc} must be integer.");
					var ptr = Read(instruction.B, $"i{pc}.ptradd.base");
					var offset = Read(instruction.C, $"i{pc}.ptradd.offset");
					offset = CastIntegerToPointerWidth(offset, offsetType, $"i{pc}.ptradd.offset.cast");

					// ptr + 0 is exactly the same pointer; do not materialize a GEP.
					if (offset == "0") {
						Write(instruction.A, CyberLowType.Ptr, ptr);
						return false;
					}

					// getelementptr does not read memory. Reuse identical calculations in
					// the current basic block. The cache is cleared at every block boundary
					// so the reused SSA definition always dominates its use.
					var key = (ptr, offset);
					if (!_gepCache.TryGetValue(key, out var result)) {
						result = Temp($"i{pc}.ptradd");
						Line($"  {result} = getelementptr i8, ptr {ptr}, {PointerIntType()} {offset}");
						_gepCache.Add(key, result);
					}
					Write(instruction.A, CyberLowType.Ptr, result);
					return false;
				}

				case CyberLowOp.Load:
				{
					if (ValueType(function, instruction.B) != CyberLowType.Ptr)
						throw new InvalidOperationException($"load address at {function.Name}:pc{pc} must be ptr.");
					var type = ValueType(function, instruction.A);
					var ptr = Read(instruction.B, $"i{pc}.load.addr");
					if (_memoryValueCache.TryGetValue(ptr, out var cached) && cached.Type == type) {
						Write(instruction.A, type, cached.Value);
						return false;
					}

					var result = Temp($"i{pc}.load");
					// Raw pointers may address packed C fields. Low IR does not prove
					// pointer alignment, so LLVM must not assume natural alignment.
					Line($"  {result} = load {Type(type)}, ptr {ptr}, align 1");
					_memoryValueCache[ptr] = (type, result);
					Write(instruction.A, type, result);
					return false;
				}

				case CyberLowOp.Store:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"store address at {function.Name}:pc{pc} must be ptr.");
					var srcType = ValueType(function, instruction.B);
					var ptr = Read(instruction.A, $"i{pc}.store.addr");
					var value = Read(instruction.B, $"i{pc}.store.value");

					// If the exact address already provably contains this exact SSA value,
					// another non-volatile store is redundant. Unknown aliasing writes clear
					// this cache, so this never crosses a potentially mutating operation.
					if (_memoryValueCache.TryGetValue(ptr, out var cached)
						&& cached.Type == srcType
						&& cached.Value == value)
						return false;

					Line($"  store {Type(srcType)} {value}, ptr {ptr}, align 1");
					InvalidateMemoryValueCache();
					_memoryValueCache[ptr] = (srcType, value);
					return false;
				}

				case CyberLowOp.VolatileLoad:
				case CyberLowOp.AtomicLoad:
				{
					var type = ValueType(function, instruction.A);
					if (ValueType(function, instruction.B) != CyberLowType.Ptr)
						throw new InvalidOperationException($"{instruction.Op} requires a pointer address.");
					var ptr = Read(instruction.B, $"i{pc}.atomic.addr");
					var result = Temp($"i{pc}.atomic.load");
					if (instruction.Op == CyberLowOp.AtomicLoad)
						Line($"  {result} = load atomic {Type(type)}, ptr {ptr} {AtomicOrdering(instruction.D)}, align {Alignment(type)}");
					else
						Line($"  {result} = load volatile {Type(type)}, ptr {ptr}, align 1");
					InvalidateMemoryValueCache(); // never forward/elide MMIO/atomic accesses
					Write(instruction.A, type, result);
					return false;
				}

				case CyberLowOp.VolatileStore:
				case CyberLowOp.AtomicStore:
				{
					var type = ValueType(function, instruction.B);
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"{instruction.Op} requires a pointer address.");
					var ptr = Read(instruction.A, $"i{pc}.atomic.addr");
					var value = Read(instruction.B, $"i{pc}.atomic.value");
					if (instruction.Op == CyberLowOp.AtomicStore)
						Line($"  store atomic {Type(type)} {value}, ptr {ptr} {AtomicOrdering(instruction.D)}, align {Alignment(type)}");
					else
						Line($"  store volatile {Type(type)} {value}, ptr {ptr}, align 1");
					InvalidateMemoryValueCache();
					return false;
				}

				case CyberLowOp.AtomicExchange:
				case CyberLowOp.AtomicFetchAdd:
				case CyberLowOp.AtomicFetchSub:
				case CyberLowOp.AtomicFetchAnd:
				case CyberLowOp.AtomicFetchOr:
				case CyberLowOp.AtomicFetchXor:
				{
					var type = ValueType(function, instruction.A);
					var ptr = Read(instruction.B, $"i{pc}.rmw.addr");
					var value = Read(instruction.C, $"i{pc}.rmw.value");
					var operation = instruction.Op switch {
						CyberLowOp.AtomicExchange => "xchg",
						CyberLowOp.AtomicFetchAdd => "add",
						CyberLowOp.AtomicFetchSub => "sub",
						CyberLowOp.AtomicFetchAnd => "and",
						CyberLowOp.AtomicFetchOr => "or",
						CyberLowOp.AtomicFetchXor => "xor",
						_ => throw new InvalidOperationException("Unknown atomic RMW opcode")
					};
					var result = Temp($"i{pc}.rmw");
					Line($"  {result} = atomicrmw {operation} ptr {ptr}, {Type(type)} {value} {AtomicOrdering(instruction.D)}");
					InvalidateMemoryValueCache();
					Write(instruction.A, type, result);
					return false;
				}

				case CyberLowOp.AtomicCompareExchange:
				{
					var type = ValueType(function, instruction.A);
					var ptr = Read(instruction.B, $"i{pc}.cas.addr");
					var expected = Read(instruction.C, $"i{pc}.cas.expected");
					var desired = Read(instruction.D, $"i{pc}.cas.desired");
					var pair = Temp($"i{pc}.cas.pair");
					var old = Temp($"i{pc}.cas.old");
					var (successOrder, failureOrder) = CyberLowVerifier.DecodeCompareExchangeOrders(instruction);
					Line($"  {pair} = cmpxchg ptr {ptr}, {Type(type)} {expected}, {Type(type)} {desired} {AtomicOrdering(successOrder)} {AtomicOrdering(failureOrder)}");
					Line($"  {old} = extractvalue {{ {Type(type)}, i1 }} {pair}, 0");
					InvalidateMemoryValueCache();
					Write(instruction.A, type, old);
					return false;
				}

				case CyberLowOp.AtomicFence:
					Line($"  fence {AtomicOrdering(instruction.D)}");
					InvalidateMemoryValueCache();
					return false;

				case CyberLowOp.MemCopy:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr || ValueType(function,
						instruction.B) != CyberLowType.Ptr)
						throw new InvalidOperationException($"memcopy addresses at {function.Name}:pc{pc} must be ptr.");
					var sizeType = ValueType(function, instruction.C);
					if (!IsInteger(sizeType))
						throw new InvalidOperationException($"memcopy size at {function.Name}:pc{pc} must be integer.");
					var dst = Read(instruction.A, $"i{pc}.memcpy.dst");
					var src = Read(instruction.B, $"i{pc}.memcpy.src");
					var size = Read(instruction.C, $"i{pc}.memcpy.size");
					size = CastIntegerToPointerWidth(size, sizeType, $"i{pc}.memcpy.size.cast");
					Line($"  call ptr {ExternalSymbol(MemoryHooks.Copy)}(ptr {dst}, ptr {src}, {PointerIntType()} {size})");
					InvalidateMemoryValueCache();
					return false;
				}

				case CyberLowOp.MemSet:
				{
					if (ValueType(function, instruction.A) != CyberLowType.Ptr)
						throw new InvalidOperationException($"memset destination at {function.Name}:pc{pc} must be ptr.");
					var byteType = ValueType(function, instruction.B);
					var sizeType = ValueType(function, instruction.C);
					if (!IsInteger(byteType) || !IsInteger(sizeType))
						throw new InvalidOperationException($"memset byte/size at {function.Name}:pc{pc} must be integers.");
					var dst = Read(instruction.A, $"i{pc}.memset.dst");
					var byteValue = Read(instruction.B, $"i{pc}.memset.byte");
					if (byteType != CyberLowType.I32 && byteType != CyberLowType.U32) {
						var byteCast = Temp($"i{pc}.memset.byte.cast");
						var castOp = BitWidth(byteType) > 32 ? "trunc" : "zext";
						Line($"  {byteCast} = {castOp} {Type(byteType)} {byteValue} to i32");
						byteValue = byteCast;
					}
					var size = Read(instruction.C, $"i{pc}.memset.size");
					size = CastIntegerToPointerWidth(size, sizeType, $"i{pc}.memset.size.cast");
					Line($"  call ptr {ExternalSymbol(MemoryHooks.Set)}(ptr {dst}, i32 {byteValue}, {PointerIntType()} {size})");
					InvalidateMemoryValueCache();
					return false;
				}

				case CyberLowOp.Trap:
					Line($"  ; Cyber trap: {EscapeComment(_module.Strings[instruction.A])}");
					Line("  call void @llvm.trap()");
					Line("  unreachable");
					return true;

				case CyberLowOp.InlineAsm:
					EmitInlineAsm(function, pc, instruction);
					InvalidateMemoryValueCache();
					return false;

				default:
					throw new InvalidOperationException($"LLVM backend does not implement Low IR opcode {instruction.Op}.");
			}
		}

		private static string AtomicOrdering(int order) => order switch {
			0 => "monotonic",
			1 => "acquire",
			2 => "release",
			3 => "acq_rel",
			4 => "seq_cst",
			_ => throw new InvalidOperationException($"Invalid atomic memory order {order}.")
		};

		private void InvalidateMemoryValueCache() => _memoryValueCache.Clear();

		private void EmitInlineAsm(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			if ((uint)instruction.A >= (uint)function.InlineAssembly.Length)
				throw new InvalidOperationException($"Inline asm at {function.Name}:pc{pc} references invalid descriptor {instruction.A}.");
			var asm = function.InlineAssembly[instruction.A];
			var outputs = asm.Operands.Where(operand => operand.Direction is CyberLowAsmOperandDirection.Out or CyberLowAsmOperandDirection.InOut).ToArray();
			var inputs = asm.Operands.Where(operand => operand.Direction == CyberLowAsmOperandDirection.In).ToArray();
			var inouts = asm.Operands.Where(operand => operand.Direction == CyberLowAsmOperandDirection.InOut).ToArray();

			var placeholderIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
			for (var i = 0; i < outputs.Length; i++)
				placeholderIndexes[outputs[i].Placeholder] = i;
			for (var i = 0; i < inputs.Length; i++)
				placeholderIndexes[inputs[i].Placeholder] = outputs.Length + i;

			var constraints = new List<string>();
			foreach (var output in outputs)
				constraints.Add("=" + output.Constraint);
			foreach (var input in inputs)
				constraints.Add(input.Constraint);
			foreach (var inout in inouts) {
				var outputIndex = Array.IndexOf(outputs, inout);
				if (outputIndex < 0) throw new InvalidOperationException("Inline asm inout operand is missing its output constraint.");
				constraints.Add(outputIndex.ToString(CultureInfo.InvariantCulture));
			}
			foreach (var clobber in asm.Clobbers)
				constraints.Add("~{" + clobber.Trim().Trim('{', '}') + "}");

			var arguments = new List<string>();
			foreach (var input in inputs)
				arguments.Add($"{Type(input.Type)} {Read(input.InputValueId, $"i{pc}.asm.{input.Placeholder}.in")}");
			foreach (var inout in inouts)
				arguments.Add($"{Type(inout.Type)} {Read(inout.InputValueId, $"i{pc}.asm.{inout.Placeholder}.inout")}");

			var template = RenderAsmTemplate(asm.Template, placeholderIndexes);
			var sideEffect = asm.Options.Contains("pure",
				StringComparer.OrdinalIgnoreCase) ? string.Empty : " sideeffect";
			var dialect = string.Equals(asm.Syntax, "intel",
				StringComparison.OrdinalIgnoreCase) ? " inteldialect" : string.Empty;
			var constraintText = string.Join(',', constraints);
			var argumentText = string.Join(", ", arguments);

			if (outputs.Length == 0) {
				Line($"  call void asm{sideEffect}{dialect} \"{EscapeString(template)}\", \"{EscapeString(constraintText)}\"({argumentText})");
				return;
			}

			if (outputs.Length == 1) {
				var result = Temp($"i{pc}.asm");
				Line($"  {result} = call {Type(outputs[0].Type)} asm{sideEffect}{dialect} \"{EscapeString(template)}\", \"{EscapeString(constraintText)}\"({argumentText})");
				Write(outputs[0].OutputValueId, outputs[0].Type, result);
				return;
			}

			var aggregateType = "{ " + string.Join(", ", outputs.Select(output => Type(output.Type))) + " }";
			var aggregate = Temp($"i{pc}.asm.multi");
			Line($"  {aggregate} = call {aggregateType} asm{sideEffect}{dialect} \"{EscapeString(template)}\", \"{EscapeString(constraintText)}\"({argumentText})");
			for (var i = 0; i < outputs.Length; i++) {
				var extracted = Temp($"i{pc}.asm.out{i}");
				Line($"  {extracted} = extractvalue {aggregateType} {aggregate}, {i}");
				Write(outputs[i].OutputValueId, outputs[i].Type, extracted);
			}
		}

		private static string RenderAsmTemplate(string template, Dictionary<string, int> placeholderIndexes) {
			var builder = new StringBuilder();
			for (var i = 0; i < template.Length; i++) {
				var ch = template[i];
				if (ch == '$') {
					builder.Append("$$");
					continue;
				}
				if (ch == '{' && i + 1 < template.Length && template[i + 1] == '{') {
					builder.Append('{');
					i++;
					continue;
				}
				if (ch == '}' && i + 1 < template.Length && template[i + 1] == '}') {
					builder.Append('}');
					i++;
					continue;
				}
				if (ch != '{') {
					builder.Append(ch);
					continue;
				}

				var close = template.IndexOf('}', i + 1);
				if (close < 0)
					throw new InvalidOperationException("Inline asm template contains an unterminated placeholder.");
				var name = template[(i + 1)..close].Trim();
				if (!placeholderIndexes.TryGetValue(name, out var index))
					throw new InvalidOperationException($"Inline asm template references unknown operand '{{{name}}}'.");
				builder.Append('$').Append(index.ToString(CultureInfo.InvariantCulture));
				i = close;
			}
			return builder.ToString();
		}

		private void EmitBinary(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			var dstType = ValueType(function, instruction.A);
			var leftType = ValueType(function, instruction.B);
			var rightType = ValueType(function, instruction.C);
			RequireSame(dstType, leftType, function, pc);
			RequireSame(leftType, rightType, function, pc);

			var result = Temp($"i{pc}.bin");
			Line($"  {result} = {BinaryOpcode(instruction.Op, dstType)} {Type(dstType)} {Read(instruction.B, $"i{pc}.lhs")}, {Read(instruction.C, $"i{pc}.rhs")}");
			Write(instruction.A, dstType, result);
		}

		private void EmitNeg(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			var dstType = ValueType(function, instruction.A);
			var srcType = ValueType(function, instruction.B);
			RequireSame(dstType, srcType, function, pc);
			var src = Read(instruction.B, $"i{pc}.neg.src");
			var result = Temp($"i{pc}.neg");
			if (IsFloat(dstType)) Line($"  {result} = fneg {Type(dstType)} {src}");
			else if (IsInteger(dstType)) Line($"  {result} = sub {Type(dstType)} 0, {src}");
			else throw new InvalidOperationException($"neg at {function.Name}:pc{pc} requires integer/float, got {dstType}.");
			Write(instruction.A, dstType, result);
		}

		private void EmitCompare(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			if (ValueType(function, instruction.A) != CyberLowType.Bool)
				throw new InvalidOperationException($"comparison destination at {function.Name}:pc{pc} must be bool.");
			var leftType = ValueType(function, instruction.B);
			var rightType = ValueType(function, instruction.C);
			RequireSame(leftType, rightType, function, pc);
			var left = Read(instruction.B, $"i{pc}.cmp.lhs");
			var right = Read(instruction.C, $"i{pc}.cmp.rhs");
			if (TryFoldCompare(instruction.Op, leftType, left, right, out var folded)) {
				Write(instruction.A, CyberLowType.Bool, folded ? "true" : "false");
				return;
			}

			var result = Temp($"i{pc}.cmp");
			if (IsFloat(leftType))
				Line($"  {result} = fcmp {FloatPredicate(instruction.Op)} {Type(leftType)} {left}, {right}");
			else if (IsInteger(leftType) || leftType is CyberLowType.Bool or CyberLowType.Ptr)
				Line($"  {result} = icmp {IntegerPredicate(instruction.Op, leftType)} {Type(leftType)} {left}, {right}");
			else
				throw new InvalidOperationException($"comparison at {function.Name}:pc{pc} cannot operate on {leftType}.");

			Write(instruction.A, CyberLowType.Bool, result);
		}

		private void EmitConvert(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			var dstType = ValueType(function, instruction.A);
			var srcType = ValueType(function, instruction.B);
			var converted = Convert(Read(instruction.B, $"i{pc}.conv.src"), srcType, dstType, $"i{pc}.conv");
			Write(instruction.A, dstType, converted);
		}

		private void EmitCall(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			if ((uint)instruction.B >= (uint)_module.Functions.Length)
				throw new InvalidOperationException($"Call at {function.Name}:pc{pc} references invalid function {instruction.B}.");
			var callee = _module.Functions[instruction.B];
			if (instruction.D != callee.ParameterTypes.Length)
				throw new InvalidOperationException($"Call at {function.Name}:pc{pc} has invalid argument count.");

			var args = new string[instruction.D];
			for (var i = 0; i < args.Length; i++) {
				var valueId = instruction.C + i;
				var actualType = ValueType(function, valueId);
				var expectedType = callee.ParameterTypes[i];
				RequireSame(expectedType, actualType, function, pc);
				args[i] = $"{Type(expectedType)} {Read(valueId, $"i{pc}.arg{i}")}";
			}

			var call = $"call {Type(callee.ReturnType)} {FunctionSymbol(instruction.B)}({string.Join(", ", args)})";
			if (callee.ReturnType == CyberLowType.Void) {
				if (instruction.A >= 0)
					throw new InvalidOperationException($"Void call at {function.Name}:pc{pc} unexpectedly has destination {instruction.A}.");
				Line($"  {call}");
			} else {
				if (instruction.A < 0)
					throw new InvalidOperationException($"Non-void call at {function.Name}:pc{pc} has no destination.");
				var dstType = ValueType(function, instruction.A);
				RequireSame(callee.ReturnType, dstType, function, pc);
				var result = Temp($"i{pc}.call");
				Line($"  {result} = {call}");
				Write(instruction.A, dstType, result);
			}
		}

		private void EmitIndirectCall(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			if (ValueType(function, instruction.B) != CyberLowType.Ptr)
				throw new InvalidOperationException($"Indirect call target at {function.Name}:pc{pc} must be ptr.");
			if (instruction.D < 0 || instruction.C < 0 || instruction.C + instruction.D > function.ValueTypes.Length)
				throw new InvalidOperationException($"Indirect call argument range at {function.Name}:pc{pc} is invalid.");

			var args = new string[instruction.D];
			for (var i = 0; i < args.Length; i++) {
				var valueId = instruction.C + i;
				var type = ValueType(function, valueId);
				args[i] = $"{Type(type)} {Read(valueId, $"i{pc}.indirect.arg{i}")}";
			}

			var target = Read(instruction.B, $"i{pc}.indirect.target");
			if (instruction.A < 0) {
				Line($"  call void {target}({string.Join(", ", args)})");
				return;
			}

			var returnType = ValueType(function, instruction.A);
			var result = Temp($"i{pc}.indirect.call");
			Line($"  {result} = call {Type(returnType)} {target}({string.Join(", ", args)})");
			Write(instruction.A, returnType, result);
		}

		private void EmitHostCall(CyberLowFunction function, int pc, CyberLowInstruction instruction) {
			if ((uint)instruction.B >= (uint)_module.HostImports.Length)
				throw new InvalidOperationException($"Host call at {function.Name}:pc{pc} references invalid import {instruction.B}.");
			var import = _module.HostImports[instruction.B];
			if (instruction.D != import.ParameterTypes.Length)
				throw new InvalidOperationException($"Host call '{import.Name}' at {function.Name}:pc{pc} has invalid argument count.");

			var args = new string[instruction.D];
			for (var i = 0; i < args.Length; i++) {
				var valueId = instruction.C + i;
				RequireSame(import.ParameterTypes[i], ValueType(function, valueId), function, pc);
				args[i] = Read(valueId, $"i{pc}.host.arg{i}");
			}

			if (import.Name.StartsWith("native.c:", StringComparison.Ordinal)) {
				var symbol = import.Name["native.c:".Length..];
				var typedArgs = string.Join(", ", args.Select((arg, i) => $"{Type(import.ParameterTypes[i])} {arg}"));
				if (import.ReturnType == CyberLowType.Void) {
					Line($"  call void {ExternalSymbol(symbol)}({typedArgs})");
					if (instruction.A != -1)
						throw new InvalidOperationException($"Void native import '{symbol}' unexpectedly has destination {instruction.A}.");
					return;
				}

				var result = Temp($"i{pc}.native.call");
				Line($"  {result} = call {Type(import.ReturnType)} {ExternalSymbol(symbol)}({typedArgs})");
				Write(instruction.A, import.ReturnType, result);
				return;
			}

			throw new InvalidOperationException($"LLVM backend has no native binding for runtime import '{import.Name}'.");
		}

		private void InitializeDebugMetadata() {
			_debugEmptyNode = AddDebugMetadata("!{}");
			var file = GetDebugFile(_project.RootSource);
			_debugCompileUnit = AddDebugMetadata(
				$"distinct !DICompileUnit(language: DW_LANG_C_plus_plus_14, file: !{file}, producer: \"Cyber Compiler 0.1.0\", isOptimized: false, runtimeVersion: 0, emissionKind: FullDebug, enums: !{_debugEmptyNode})");
			_debugInfoVersionFlag = AddDebugMetadata("!{i32 2, !\"Debug Info Version\", i32 3}");
			_debugFormatFlag = UsesCodeViewDebug(_project.Target)
				? AddDebugMetadata("!{i32 2, !\"CodeView\", i32 1}")
				: AddDebugMetadata("!{i32 2, !\"Dwarf Version\", i32 4}");
			_debugIdent = AddDebugMetadata("!{!\"Cyber Compiler 0.1.0\"}");
		}

		private int CreateDebugSubprogram(int functionIndex, CyberLowFunction function) {
			var debug = function.DebugInfo ?? throw new InvalidOperationException("Debug subprogram requested without source metadata.");
			var file = GetDebugFile(debug.SourcePath);
			var (line, _) = GetDebugPosition(debug.SourcePath, debug.SourceStart);
			var subroutineType = GetDebugSubroutineType(function);
			var linkageName = UsesDirectNativeMain && functionIndex == _module.EntryFunction
				? _project.Target.EntrySymbol
				: function.IsExported ? function.Name : $"__cyber_f{functionIndex}";
			return AddDebugMetadata(
				$"distinct !DISubprogram(name: \"{EscapeString(debug.DisplayName)}\", linkageName: \"{EscapeString(linkageName)}\", scope: !{file}, file: !{file}, line: {line}, type: !{subroutineType}, scopeLine: {line}, spFlags: DISPFlagDefinition, unit: !{_debugCompileUnit}, retainedNodes: !{_debugEmptyNode})");
		}

		private int GetDebugSubroutineType(CyberLowFunction function) {
			var types = new List<string> {
				function.ReturnType == CyberLowType.Void ? "null" : $"!{GetDebugType(function.ReturnType)}"
			};
			types.AddRange(function.ParameterTypes.Select(type => $"!{GetDebugType(type)}"));
			var tuple = AddDebugMetadata("!{" + string.Join(", ", types) + "}");
			return AddDebugMetadata($"!DISubroutineType(types: !{tuple})");
		}

		private int GetDebugType(CyberLowType type) {
			if (_debugTypeIds.TryGetValue(type, out var existing))
				return existing;

			string node = type switch {
				CyberLowType.Bool => "!DIBasicType(name: \"bool\", size: 8, encoding: DW_ATE_boolean)",
				CyberLowType.I8 => "!DIBasicType(name: \"i8\", size: 8, encoding: DW_ATE_signed)",
				CyberLowType.I16 => "!DIBasicType(name: \"i16\", size: 16, encoding: DW_ATE_signed)",
				CyberLowType.I32 => "!DIBasicType(name: \"i32\", size: 32, encoding: DW_ATE_signed)",
				CyberLowType.I64 => "!DIBasicType(name: \"i64\", size: 64, encoding: DW_ATE_signed)",
				CyberLowType.U8 => "!DIBasicType(name: \"u8\", size: 8, encoding: DW_ATE_unsigned)",
				CyberLowType.U16 => "!DIBasicType(name: \"u16\", size: 16, encoding: DW_ATE_unsigned)",
				CyberLowType.U32 => "!DIBasicType(name: \"u32\", size: 32, encoding: DW_ATE_unsigned)",
				CyberLowType.U64 => "!DIBasicType(name: \"u64\", size: 64, encoding: DW_ATE_unsigned)",
				CyberLowType.F32 => "!DIBasicType(name: \"f32\", size: 32, encoding: DW_ATE_float)",
				CyberLowType.F64 => "!DIBasicType(name: \"f64\", size: 64, encoding: DW_ATE_float)",
				CyberLowType.Isize => $"!DIBasicType(name: \"isize\", size: {_pointerBits}, encoding: DW_ATE_signed)",
				CyberLowType.Usize => $"!DIBasicType(name: \"usize\", size: {_pointerBits}, encoding: DW_ATE_unsigned)",
				CyberLowType.Ptr => $"!DIDerivedType(tag: DW_TAG_pointer_type, baseType: null, size: {_pointerBits})",
				_ => throw new InvalidOperationException($"Cannot create debug type for {type}.")
			};
			var id = AddDebugMetadata(node);
			_debugTypeIds[type] = id;
			return id;
		}

		private void PrepareFunctionDebugMaps(CyberLowFunction function) {
			_currentDebugVariableIds.Clear();
			_currentDebugLocations.Clear();
			if (!_emitDebugInfo || _currentDebugSubprogram < 0 || function.DebugInfo is null)
				return;

			foreach (var point in function.DebugInfo.SequencePoints) {
				if ((uint)point.Pc >= (uint)function.Code.Length) continue;
				var (line, column) = GetDebugPosition(function.DebugInfo.SourcePath, point.SourceStart);
				_currentDebugLocations[point.Pc] = AddDebugMetadata(
					$"!DILocation(line: {line}, column: {column}, scope: !{_currentDebugSubprogram})");
			}

			foreach (var value in function.DebugInfo.Values) {
				if ((uint)value.ValueId >= (uint)function.ValueTypes.Length) continue;
				var file = GetDebugFile(function.DebugInfo.SourcePath);
				var (line, _) = GetDebugPosition(function.DebugInfo.SourcePath, value.SourceStart);
				var type = GetDebugType(function.ValueTypes[value.ValueId]);
				var argument = value.Kind == CyberLowDebugValueKind.Parameter && value.ValueId < function.ParameterTypes.Length
					? $", arg: {value.ValueId + 1}"
					: string.Empty;
				_currentDebugVariableIds[value.ValueId] = AddDebugMetadata(
					$"!DILocalVariable(name: \"{EscapeString(value.Name)}\"{argument}, scope: !{_currentDebugSubprogram}, file: !{file}, line: {line}, type: !{type})");
			}
		}

		private void EmitDebugVariableBindings(int functionIndex, CyberLowFunction function) {
			_ = functionIndex;
			if (!_emitDebugInfo || _currentDebugSubprogram < 0 || function.DebugInfo is null)
				return;

			var saved = _activeDebugLocation;
			foreach (var value in function.DebugInfo.Values) {
				if (!_currentDebugVariableIds.TryGetValue(value.ValueId, out var variableMetadata))
					continue;
				if ((uint)value.ValueId >= (uint)function.ValueTypes.Length)
					continue;

				_activeDebugLocation = DebugLocationForSource(function.DebugInfo.SourcePath, value.SourceStart);
				var type = function.ValueTypes[value.ValueId];
				switch (_storage[value.ValueId]) {
					case ValueStorageKind.Slot:
						Line($"  call void @llvm.dbg.declare(metadata ptr {Slot(value.ValueId)}, metadata !{variableMetadata}, metadata !DIExpression())");
						break;
					case ValueStorageKind.Parameter:
						Line($"  call void @llvm.dbg.value(metadata {Type(type)} %arg{value.ValueId}, metadata !{variableMetadata}, metadata !DIExpression())");
						break;
					case ValueStorageKind.BlockSsa:
					case ValueStorageKind.FunctionSsa:
						// SSA debug values are emitted at each actual definition by Write().
						break;
				}
			}
			_activeDebugLocation = saved;
		}

		private void EmitDebugValueIfNamed(int valueId, CyberLowType type, string value) {
			if (!_emitDebugInfo || _currentDebugSubprogram < 0)
				return;
			if (!_currentDebugVariableIds.TryGetValue(valueId, out var variableMetadata))
				return;
			Line($"  call void @llvm.dbg.value(metadata {Type(type)} {value}, metadata !{variableMetadata}, metadata !DIExpression())");
		}

		private int? DebugLocationForPc(int pc) =>
			_currentDebugLocations.TryGetValue(pc, out var location) ? location : null;

		private int DebugLocationForSource(string sourcePath, int sourceStart) {
			var (line, column) = GetDebugPosition(sourcePath, sourceStart);
			return AddDebugMetadata($"!DILocation(line: {line}, column: {column}, scope: !{_currentDebugSubprogram})");
		}

		private int GetDebugFile(string sourcePath) {
			var key = sourcePath;
			if (_debugFileIds.TryGetValue(key, out var existing))
				return existing;

			string fileName;
			string directory;
			if (sourcePath.StartsWith("cylib://", StringComparison.Ordinal))
			{
				fileName = sourcePath;
				directory = string.Empty;
			}
			else {
				var full = Path.GetFullPath(sourcePath);
				fileName = Path.GetFileName(full);
				directory = Path.GetDirectoryName(full) ?? string.Empty;
			}

			var id = AddDebugMetadata(
				$"!DIFile(filename: \"{EscapeString(fileName)}\", directory: \"{EscapeString(directory)}\")");
			_debugFileIds[key] = id;
			return id;
		}

		private (int Line, int Column) GetDebugPosition(string sourcePath, int sourceStart) {
			if (sourcePath.StartsWith("cylib://", StringComparison.Ordinal) || !File.Exists(sourcePath))
				return (1, 1);

			if (!_debugSources.TryGetValue(sourcePath, out var source)) {
				var text = File.ReadAllText(sourcePath);
				var starts = new List<int> { 0 };
				for (var i = 0; i < text.Length; i++)
					if (text[i] == '\n') starts.Add(i + 1);
				source = (text, starts.ToArray());
				_debugSources[sourcePath] = source;
			}

			var bounded = Math.Clamp(sourceStart, 0, source.Text.Length);
			var index = Array.BinarySearch(source.LineStarts, bounded);
			if (index < 0) index = ~index - 1;
			if (index < 0) index = 0;
			var lineStart = source.LineStarts[index];
			return (index + 1, bounded - lineStart + 1);
		}

		private int AddDebugMetadata(string node) {
			var id = _debugMetadata.Count;
			_debugMetadata.Add(node);
			return id;
		}

		private void EmitDebugMetadata() {
			Line();
			Line($"!llvm.dbg.cu = !{{!{_debugCompileUnit}}}");
			Line($"!llvm.module.flags = !{{!{_debugInfoVersionFlag}, !{_debugFormatFlag}}}");
			Line($"!llvm.ident = !{{!{_debugIdent}}}");
			for (var i = 0; i < _debugMetadata.Count; i++)
				Line($"!{i} = {_debugMetadata[i]}");
		}

		private void EmitStringLiteralGlobals() {
			var used = SelectedFunctionPairs()
				.SelectMany(pair => pair.Function.Code)
				.Where(instruction => instruction.Op == CyberLowOp.StringLiteral)
				.Select(instruction => instruction.B)
				.Distinct()
				.OrderBy(index => index);

			foreach (var index in used) {
				if ((uint)index >= (uint)_module.Strings.Length)
					throw new InvalidOperationException($"StringLiteral index {index} is outside the module string table.");

				var text = _module.Strings[index];
				var (unitType, unitAlign, units) = EncodeStringLiteral(text);
				var arrayType = $"[{units.Length} x {unitType}]";
				var initializer = units.Length == 0
					? "zeroinitializer"
					: "[" + string.Join(", ", units.Select(value => $"{unitType} {value.ToString(CultureInfo.InvariantCulture)}")) + "]";
				Line($"{StringDataSymbol(index)} = private unnamed_addr constant {arrayType} {initializer}, align {unitAlign}");
				var pointerInt = PointerIntType();
				var descriptorAlign = _pointerBits / 8;
				Line($"{StringObjectSymbol(index)} = private constant {{ ptr, {pointerInt}, {pointerInt} }} {{ ptr {StringDataSymbol(index)}, {pointerInt} {units.Length}, {pointerInt} {units.Length} }}, align {descriptorAlign}");
			}
		}

		private void EmitCStringLiteralGlobals() {
			var used = SelectedFunctionPairs()
				.SelectMany(pair => pair.Function.Code)
				.Where(instruction => instruction.Op == CyberLowOp.CStringLiteral)
				.Select(instruction => instruction.B)
				.Distinct()
				.OrderBy(index => index);

			foreach (var index in used) {
				if ((uint)index >= (uint)_module.Strings.Length)
					throw new InvalidOperationException($"CStringLiteral index {index} is outside the module string table.");

				var bytes = Encoding.UTF8.GetBytes(_module.Strings[index]);
				var length = bytes.Length + 1;
				Line($"{CStringDataSymbol(index)} = private unnamed_addr constant [{length} x i8] c\"{EscapeLlvmCString(bytes)}\", align 1");
			}
		}

		private (string UnitType, int UnitAlign, ulong[] Units) EncodeStringLiteral(string text) {
			return _project.StringDefinition.Mode switch {
				CyberStringMode.Ascii => ("i8", 1, text.Select(ch => ch <= 0x7f
					? (ulong)(byte)ch
					: throw new InvalidOperationException("ASCII string literal contains a non-ASCII character.")).ToArray()),
				CyberStringMode.Utf8 => ("i8", 1, Encoding.UTF8.GetBytes(text).Select(value => (ulong)value).ToArray()),
				CyberStringMode.Utf16 => ("i16", 2, text.Select(ch => (ulong)ch).ToArray()),
				CyberStringMode.Utf32 => ("i32", 4, text.EnumerateRunes().Select(rune => (ulong)rune.Value).ToArray()),
				_ => throw new InvalidOperationException("Native StringLiteral requires a standard Cyber string mode.")
			};
		}

		private static string EscapeLlvmCString(ReadOnlySpan<byte> bytes) {
			var builder = new StringBuilder(bytes.Length + 8);
			foreach (var value in bytes) {
				if (value is >= 0x20 and <= 0x7e && value is not 0x22 and not 0x5c)
					builder.Append((char)value);
				else
					builder.Append('\\').Append(value.ToString("X2", CultureInfo.InvariantCulture));
			}
			builder.Append("\\00");
			return builder.ToString();
		}

		private static string StringDataSymbol(int index) => $"@.cyber.str.data.{index}";
		private static string StringObjectSymbol(int index) => $"@.cyber.str.obj.{index}";
		private static string CStringDataSymbol(int index) => $"@.cyber.cstr.{index}";

		private void EmitNativeMainWrapper() {
			if (_module.EntryFunction == CyberLowModule.NoEntryPoint)
				throw new InvalidOperationException("Executable Low IR module has no entry point.");
			var entry = _module.Functions[_module.EntryFunction];
			if (entry.ParameterTypes.Length != 0)
				throw new InvalidOperationException("Native main wrapper currently supports a parameterless Cyber main only.");
			if (entry.ReturnType is not (CyberLowType.I32 or CyberLowType.Void))
				throw new InvalidOperationException("Native main wrapper requires Cyber main to return i32 or void.");

			var entrySymbol = ExternalSymbol(_project.Target.EntrySymbol);
			Line("; Native ABI entry adapter. Kept only when the Cyber entry function needs an ABI wrapper.");
			if (_project.Target.Freestanding && entry.ReturnType == CyberLowType.Void) {
				Line($"define void {entrySymbol}() {{");
				Line("entry:");
				Line($"  call void {FunctionSymbol(_module.EntryFunction)}()");
				Line("  ret void");
				Line("}");
				return;
			}

			Line($"define i32 {entrySymbol}() {{");
			Line("entry:");
			if (entry.ReturnType == CyberLowType.Void) {
				Line($"  call void {FunctionSymbol(_module.EntryFunction)}()");
				Line("  ret i32 0");
			}
			else {
				Line($"  %exit.code = call i32 {FunctionSymbol(_module.EntryFunction)}()");
				Line("  ret i32 %exit.code");
			}
			Line("}");
		}

		private static ValueStorageKind[] AnalyzeStorage(CyberLowFunction function, CyberLowControlFlowGraph cfg) {
			var definitions = Enumerable.Range(0, function.ValueTypes.Length).Select(_ => new List<int>()).ToArray();
			var uses = Enumerable.Range(0, function.ValueTypes.Length).Select(_ => new List<int>()).ToArray();

			for (var pc = 0; pc < function.Code.Length; pc++) {
				var instruction = function.Code[pc];
				foreach (var destination in Destinations(function, instruction))
					if (destination >= 0) definitions[destination].Add(pc);
				foreach (var use in Uses(function, instruction))
					if (use >= 0) uses[use].Add(pc);
			}

			var dominators = ComputeDominators(cfg);
			var plan = new ValueStorageKind[function.ValueTypes.Length];
			for (var valueId = 0; valueId < plan.Length; valueId++) {
				if (valueId < function.ParameterTypes.Length && definitions[valueId].Count == 0) {
					plan[valueId] = ValueStorageKind.Parameter;
					continue;
				}

				// Re-assignments in one basic block do not need memory. The Low IR value id
				// behaves like a source variable, while the backend keeps the current SSA
				// version in _blockSsa. This turns
				//
				//   var a = 3; use(a); a = 5; use(a);
				//
				// into pure SSA instead of alloca/store/load traffic. A slot is required only
				// when a value must survive a control-flow merge/back-edge or its address is
				// explicitly materialized by StackAlloc/Store.
				if (definitions[valueId].Count != 0) {
					var firstDef = definitions[valueId][0];
					var block = cfg.BlockByInstruction[firstDef];
					var allDefinitionsInBlock = definitions[valueId].All(pc => cfg.BlockByInstruction[pc] == block);
					var allUsesInBlock = uses[valueId].All(pc => cfg.BlockByInstruction[pc] == block);
					var everyUseHasEarlierDefinition = uses[valueId].All(usePc => definitions[valueId].Any(defPc => defPc < usePc));
					if (allDefinitionsInBlock && allUsesInBlock && everyUseHasEarlierDefinition) {
						plan[valueId] = ValueStorageKind.BlockSsa;
						continue;
					}
				}

				// An immutable/single-definition value can remain one LLVM SSA value across
				// blocks when its definition dominates every use. Restrict this to blocks
				// emitted at or after the defining block so the simple streaming emitter can
				// keep the already-produced LLVM value without introducing synthetic phis.
				if (definitions[valueId].Count == 1) {
					var defPc = definitions[valueId][0];
					var defBlock = cfg.BlockByInstruction[defPc];
					var safeAcrossBlocks = uses[valueId].All(usePc => {
						var useBlock = cfg.BlockByInstruction[usePc];
						if (useBlock == defBlock) return usePc > defPc;
						return useBlock >= defBlock && dominators[useBlock].Contains(defBlock);
					});
					if (safeAcrossBlocks) {
						plan[valueId] = ValueStorageKind.FunctionSsa;
						continue;
					}
				}

				plan[valueId] = ValueStorageKind.Slot;
			}

			return plan;
		}

		private static HashSet<int>[] ComputeDominators(CyberLowControlFlowGraph cfg) {
			var count = cfg.Blocks.Length;
			var allReachable = Enumerable.Range(0, count).Where(i => cfg.Reachable[i]).ToHashSet();
			var result = new HashSet<int>[count];
			for (var block = 0; block < count; block++) {
				if (!cfg.Reachable[block])
					result[block] = new HashSet<int>();
				else if (block == 0)
					result[block] = new HashSet<int> { 0 };
				else
					result[block] = new HashSet<int>(allReachable);
			}

			var changed = true;
			while (changed) {
				changed = false;
				for (var block = 1; block < count; block++) {
					if (!cfg.Reachable[block]) continue;
					var predecessors = cfg.Blocks[block].Predecessors.Where(p => cfg.Reachable[p]).ToArray();
					HashSet<int> next;
					if (predecessors.Length == 0) {
						next = new HashSet<int> { block };
					}
					else {
						next = new HashSet<int>(result[predecessors[0]]);
						for (var i = 1; i < predecessors.Length; i++)
							next.IntersectWith(result[predecessors[i]]);
						next.Add(block);
					}

					if (!result[block].SetEquals(next)) {
						result[block] = next;
						changed = true;
					}
				}
			}

			return result;
		}

		private static IEnumerable<int> Destinations(CyberLowFunction function, CyberLowInstruction instruction) {
			switch (instruction.Op) {
				case CyberLowOp.Const:
				case CyberLowOp.Move:
				case CyberLowOp.Add:
				case CyberLowOp.Sub:
				case CyberLowOp.Mul:
				case CyberLowOp.Div:
				case CyberLowOp.Rem:
				case CyberLowOp.Neg:
				case CyberLowOp.BitAnd:
				case CyberLowOp.BitOr:
				case CyberLowOp.BitXor:
				case CyberLowOp.Shl:
				case CyberLowOp.Shr:
				case CyberLowOp.CmpEq:
				case CyberLowOp.CmpNe:
				case CyberLowOp.CmpLt:
				case CyberLowOp.CmpLe:
				case CyberLowOp.CmpGt:
				case CyberLowOp.CmpGe:
				case CyberLowOp.Convert:
				case CyberLowOp.Alloc:
				case CyberLowOp.ManagedAlloc:
				case CyberLowOp.StackAlloc:
				case CyberLowOp.StringLiteral:
				case CyberLowOp.CStringLiteral:
				case CyberLowOp.FunctionAddress:
				case CyberLowOp.PtrAdd:
				case CyberLowOp.Load:
				case CyberLowOp.VolatileLoad:
				case CyberLowOp.AtomicLoad:
				case CyberLowOp.AtomicExchange:
				case CyberLowOp.AtomicCompareExchange:
				case CyberLowOp.AtomicFetchAdd:
				case CyberLowOp.AtomicFetchSub:
				case CyberLowOp.AtomicFetchAnd:
				case CyberLowOp.AtomicFetchOr:
				case CyberLowOp.AtomicFetchXor:
					yield return instruction.A;
					break;
				case CyberLowOp.Call when instruction.A >= 0:
				case CyberLowOp.CallHost when instruction.A >= 0:
				case CyberLowOp.CallIndirect when instruction.A >= 0:
					yield return instruction.A;
					break;
				case CyberLowOp.InlineAsm:
					if ((uint)instruction.A >= (uint)function.InlineAssembly.Length) yield break;
					foreach (var operand in function.InlineAssembly[instruction.A].Operands)
						if (operand.Direction is CyberLowAsmOperandDirection.Out or CyberLowAsmOperandDirection.InOut)
							yield return operand.OutputValueId;
					break;
			}
		}

		private static IEnumerable<int> Uses(CyberLowFunction function, CyberLowInstruction instruction) {
			switch (instruction.Op) {
				case CyberLowOp.Move:
				case CyberLowOp.Neg:
				case CyberLowOp.Convert:
					yield return instruction.B;
					break;
				case CyberLowOp.Add:
				case CyberLowOp.Sub:
				case CyberLowOp.Mul:
				case CyberLowOp.Div:
				case CyberLowOp.Rem:
				case CyberLowOp.BitAnd:
				case CyberLowOp.BitOr:
				case CyberLowOp.BitXor:
				case CyberLowOp.Shl:
				case CyberLowOp.Shr:
				case CyberLowOp.CmpEq:
				case CyberLowOp.CmpNe:
				case CyberLowOp.CmpLt:
				case CyberLowOp.CmpLe:
				case CyberLowOp.CmpGt:
				case CyberLowOp.CmpGe:
					yield return instruction.B;
					yield return instruction.C;
					break;
				case CyberLowOp.Branch:
					yield return instruction.A;
					break;
				case CyberLowOp.Call:
				case CyberLowOp.CallHost:
					for (var i = 0; i < instruction.D; i++) yield return instruction.C + i;
					break;
				case CyberLowOp.CallIndirect:
					yield return instruction.B;
					for (var i = 0; i < instruction.D; i++) yield return instruction.C + i;
					break;
				case CyberLowOp.Return when instruction.A >= 0:
					yield return instruction.A;
					break;
				case CyberLowOp.Alloc:
				case CyberLowOp.ManagedAlloc:
				case CyberLowOp.StackAlloc:
					yield return instruction.B;
					break;
				case CyberLowOp.Free:
					yield return instruction.A;
					break;
				case CyberLowOp.PtrAdd:
					yield return instruction.B;
					yield return instruction.C;
					break;
				case CyberLowOp.Load:
				case CyberLowOp.VolatileLoad:
				case CyberLowOp.AtomicLoad:
					yield return instruction.B;
					break;
				case CyberLowOp.AtomicExchange:
				case CyberLowOp.AtomicFetchAdd:
				case CyberLowOp.AtomicFetchSub:
				case CyberLowOp.AtomicFetchAnd:
				case CyberLowOp.AtomicFetchOr:
				case CyberLowOp.AtomicFetchXor:
					yield return instruction.B;
					yield return instruction.C;
					break;
				case CyberLowOp.AtomicCompareExchange:
					yield return instruction.B;
					yield return instruction.C;
					yield return instruction.D;
					break;
				case CyberLowOp.VolatileStore:
				case CyberLowOp.AtomicStore:
				case CyberLowOp.Store:
					yield return instruction.A;
					yield return instruction.B;
					break;
				case CyberLowOp.MemCopy:
					yield return instruction.A;
					yield return instruction.B;
					yield return instruction.C;
					break;
				case CyberLowOp.MemSet:
					yield return instruction.A;
					yield return instruction.B;
					yield return instruction.C;
					break;
				case CyberLowOp.InlineAsm:
					if ((uint)instruction.A >= (uint)function.InlineAssembly.Length) yield break;
					foreach (var operand in function.InlineAssembly[instruction.A].Operands)
						if (operand.Direction is CyberLowAsmOperandDirection.In or CyberLowAsmOperandDirection.InOut)
							yield return operand.InputValueId;
					break;
			}
		}

		private string Read(int valueId, string hint) {
			var function = _function ?? throw new InvalidOperationException("No active LLVM function.");
			var type = ValueType(function, valueId);
			return _storage[valueId] switch {
				ValueStorageKind.Parameter => $"%arg{valueId}",
				ValueStorageKind.BlockSsa => _blockSsa.TryGetValue(valueId, out var blockValue)
					? blockValue
					: throw new InvalidOperationException($"Block SSA value v{valueId} is used before its definition in function '{function.Name}'."),
				ValueStorageKind.FunctionSsa => _functionSsa.TryGetValue(valueId, out var functionValue)
					? functionValue
					: throw new InvalidOperationException($"Function SSA value v{valueId} is used before its definition in function '{function.Name}'."),
				ValueStorageKind.Slot => EmitSlotLoad(valueId, type, hint),
				_ => throw new InvalidOperationException("Unknown LLVM value storage kind.")
			};
		}

		private void Write(int valueId, CyberLowType type, string value) {
			switch (_storage[valueId]) {
				case ValueStorageKind.BlockSsa:
					_blockSsa[valueId] = value;
					EmitDebugValueIfNamed(valueId, type, value);
					break;
				case ValueStorageKind.FunctionSsa:
					if (_functionSsa.ContainsKey(valueId))
						throw new InvalidOperationException($"Function SSA value v{valueId} unexpectedly has multiple definitions.");
					_functionSsa[valueId] = value;
					EmitDebugValueIfNamed(valueId, type, value);
					break;
				case ValueStorageKind.Slot:
					Line($"  store {Type(type)} {value}, ptr {Slot(valueId)}, align {Alignment(type)}");
					break;
				case ValueStorageKind.Parameter:
					throw new InvalidOperationException($"Immutable parameter v{valueId} unexpectedly receives a Low IR write.");
			}
		}

		private string EmitSlotLoad(int valueId, CyberLowType type, string hint) {
			var result = Temp(hint);
			Line($"  {result} = load {Type(type)}, ptr {Slot(valueId)}, align {Alignment(type)}");
			return result;
		}

		private string TargetLabel(int targetPc) {
			var cfg = _cfg ?? throw new InvalidOperationException("No active CFG.");
			if ((uint)targetPc >= (uint)cfg.BlockByInstruction.Length)
				throw new InvalidOperationException($"Invalid Low IR branch target {targetPc}.");
			return BlockLabel(cfg.BlockByInstruction[targetPc]);
		}

		private static string BlockLabel(int blockId) => blockId == 0 ? "entry" : $"bb{blockId}";

		private string Convert(string value, CyberLowType source, CyberLowType destination, string hint) {
			if (source == destination) return value;

			var result = Temp(hint);
			if (source == CyberLowType.Ptr && IsInteger(destination)) {
				Line($"  {result} = ptrtoint ptr {value} to {Type(destination)}");
				return result;
			}
			if (IsInteger(source) && destination == CyberLowType.Ptr) {
				Line($"  {result} = inttoptr {Type(source)} {value} to ptr");
				return result;
			}
			if (IsInteger(source) && IsInteger(destination)) {
				var sourceBits = BitWidth(source);
				var destinationBits = BitWidth(destination);
				if (sourceBits == destinationBits) return value;
				var op = destinationBits < sourceBits ? "trunc" : (IsSigned(source) ? "sext" : "zext");
				Line($"  {result} = {op} {Type(source)} {value} to {Type(destination)}");
				return result;
			}
			if (IsInteger(source) && IsFloat(destination)) {
				Line($"  {result} = {(IsSigned(source) ? "sitofp" : "uitofp")} {Type(source)} {value} to {Type(destination)}");
				return result;
			}
			if (IsFloat(source) && IsInteger(destination)) {
				Line($"  {result} = {(IsSigned(destination) ? "fptosi" : "fptoui")} {Type(source)} {value} to {Type(destination)}");
				return result;
			}
			if (IsFloat(source) && IsFloat(destination)) {
				Line($"  {result} = {(BitWidth(destination) > BitWidth(source) ? "fpext" : "fptrunc")} {Type(source)} {value} to {Type(destination)}");
				return result;
			}

			throw new InvalidOperationException($"LLVM backend cannot convert {source} to {destination}.");
		}

		private string CastIntegerToPointerWidth(string value, CyberLowType type, string hint) {
			var desired = _pointerBits;
			var actual = BitWidth(type);
			if (actual == desired) return value;
			var result = Temp(hint);
			var op = actual > desired ? "trunc" : (IsSigned(type) ? "sext" : "zext");
			Line($"  {result} = {op} {Type(type)} {value} to {PointerIntType()}");
			return result;
		}

		private static string BinaryOpcode(CyberLowOp op, CyberLowType type) {
			if (IsFloat(type)) {
				return op switch {
					CyberLowOp.Add => "fadd",
					CyberLowOp.Sub => "fsub",
					CyberLowOp.Mul => "fmul",
					CyberLowOp.Div => "fdiv",
					CyberLowOp.Rem => "frem",
					_ => throw new InvalidOperationException($"Floating type {type} does not support {op}.")
				};
			}

			if (!IsInteger(type))
				throw new InvalidOperationException($"Low IR arithmetic {op} requires integer/float, got {type}.");

			return op switch {
				CyberLowOp.Add => "add",
				CyberLowOp.Sub => "sub",
				CyberLowOp.Mul => "mul",
				CyberLowOp.Div => IsSigned(type) ? "sdiv" : "udiv",
				CyberLowOp.Rem => IsSigned(type) ? "srem" : "urem",
				CyberLowOp.BitAnd => "and",
				CyberLowOp.BitOr => "or",
				CyberLowOp.BitXor => "xor",
				CyberLowOp.Shl => "shl",
				CyberLowOp.Shr => IsSigned(type) ? "ashr" : "lshr",
				_ => throw new InvalidOperationException($"Integer type {type} does not support {op}.")
			};
		}

		private static bool TryParseBoolConstant(string value, out bool result) {
			if (value is "1" or "true") {
				result = true;
				return true;
			}
			if (value is "0" or "false") {
				result = false;
				return true;
			}
			result = false;
			return false;
		}

		private static bool TryFoldCompare(CyberLowOp op, CyberLowType type, string left, string right, out bool result) {
			result = false;

			if (type == CyberLowType.Bool
				&& TryParseBoolConstant(left, out var leftBool)
				&& TryParseBoolConstant(right, out var rightBool)) {
				result = op switch {
					CyberLowOp.CmpEq => leftBool == rightBool,
					CyberLowOp.CmpNe => leftBool != rightBool,
					_ => false
				};
				return op is CyberLowOp.CmpEq or CyberLowOp.CmpNe;
			}

			if (type == CyberLowType.Ptr) {
				if (left == "null" && right == "null") {
					result = op == CyberLowOp.CmpEq;
					return op is CyberLowOp.CmpEq or CyberLowOp.CmpNe;
				}
				return false;
			}

			if (!IsInteger(type))
				return false;

			if (IsSigned(type)) {
				if (!long.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lhs)
					|| !long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rhs))
					return false;
				result = op switch {
					CyberLowOp.CmpEq => lhs == rhs,
					CyberLowOp.CmpNe => lhs != rhs,
					CyberLowOp.CmpLt => lhs < rhs,
					CyberLowOp.CmpLe => lhs <= rhs,
					CyberLowOp.CmpGt => lhs > rhs,
					CyberLowOp.CmpGe => lhs >= rhs,
					_ => false
				};
				return op is CyberLowOp.CmpEq or CyberLowOp.CmpNe or CyberLowOp.CmpLt or CyberLowOp.CmpLe or CyberLowOp.CmpGt or CyberLowOp.CmpGe;
			}

			if (!ulong.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ulhs)
				|| !ulong.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out var urhs))
				return false;
			result = op switch {
				CyberLowOp.CmpEq => ulhs == urhs,
				CyberLowOp.CmpNe => ulhs != urhs,
				CyberLowOp.CmpLt => ulhs < urhs,
				CyberLowOp.CmpLe => ulhs <= urhs,
				CyberLowOp.CmpGt => ulhs > urhs,
				CyberLowOp.CmpGe => ulhs >= urhs,
				_ => false
			};
			return op is CyberLowOp.CmpEq or CyberLowOp.CmpNe or CyberLowOp.CmpLt or CyberLowOp.CmpLe or CyberLowOp.CmpGt or CyberLowOp.CmpGe;
		}

		private static string FloatPredicate(CyberLowOp op) => op switch {
			CyberLowOp.CmpEq => "oeq",
			CyberLowOp.CmpNe => "one",
			CyberLowOp.CmpLt => "olt",
			CyberLowOp.CmpLe => "ole",
			CyberLowOp.CmpGt => "ogt",
			CyberLowOp.CmpGe => "oge",
			_ => throw new InvalidOperationException($"{op} is not a comparison.")
		};

		private static string IntegerPredicate(CyberLowOp op, CyberLowType type) => op switch {
			CyberLowOp.CmpEq => "eq",
			CyberLowOp.CmpNe => "ne",
			CyberLowOp.CmpLt => IsSigned(type) ? "slt" : "ult",
			CyberLowOp.CmpLe => IsSigned(type) ? "sle" : "ule",
			CyberLowOp.CmpGt => IsSigned(type) ? "sgt" : "ugt",
			CyberLowOp.CmpGe => IsSigned(type) ? "sge" : "uge",
			_ => throw new InvalidOperationException($"{op} is not a comparison.")
		};

		private static CyberLowType ValueType(CyberLowFunction function, int valueId) {
			if ((uint)valueId >= (uint)function.ValueTypes.Length)
				throw new InvalidOperationException($"Function '{function.Name}' references invalid Low IR value {valueId}.");
			return function.ValueTypes[valueId];
		}

		private static void RequireSame(CyberLowType expected, CyberLowType actual, CyberLowFunction function, int pc) {
			if (expected != actual)
				throw new InvalidOperationException($"Low IR type mismatch at {function.Name}:pc{pc}: expected {expected}, got {actual}.");
		}

		private string Type(CyberLowType type) => type switch {
			CyberLowType.Void => "void",
			CyberLowType.Bool => "i1",
			CyberLowType.I8 or CyberLowType.U8 => "i8",
			CyberLowType.I16 or CyberLowType.U16 => "i16",
			CyberLowType.I32 or CyberLowType.U32 => "i32",
			CyberLowType.I64 or CyberLowType.U64 => "i64",
			CyberLowType.F32 => "float",
			CyberLowType.F64 => "double",
			CyberLowType.Isize or CyberLowType.Usize => PointerIntType(),
			CyberLowType.Ptr => "ptr",
			_ => throw new InvalidOperationException($"Unknown Low IR type {type}.")
		};

		private int Alignment(CyberLowType type) => type switch {
			CyberLowType.Bool or CyberLowType.I8 or CyberLowType.U8 => 1,
			CyberLowType.I16 or CyberLowType.U16 => 2,
			CyberLowType.I32 or CyberLowType.U32 or CyberLowType.F32 => 4,
			CyberLowType.I64 or CyberLowType.U64 or CyberLowType.F64 => 8,
			CyberLowType.Isize or CyberLowType.Usize or CyberLowType.Ptr => _pointerBits / 8,
			_ => 1
		};

		private int BitWidth(CyberLowType type) => type switch {
			CyberLowType.Bool => 1,
			CyberLowType.I8 or CyberLowType.U8 => 8,
			CyberLowType.I16 or CyberLowType.U16 => 16,
			CyberLowType.I32 or CyberLowType.U32 or CyberLowType.F32 => 32,
			CyberLowType.I64 or CyberLowType.U64 or CyberLowType.F64 => 64,
			CyberLowType.Isize or CyberLowType.Usize or CyberLowType.Ptr => _pointerBits,
			_ => throw new InvalidOperationException($"Type {type} has no bit width.")
		};

		private static bool IsInteger(CyberLowType type) => type is
			CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or
			CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or
			CyberLowType.Isize or CyberLowType.Usize;

		private static bool IsSigned(CyberLowType type) => type is
			CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;

		private static bool IsFloat(CyberLowType type) => type is CyberLowType.F32 or CyberLowType.F64;

		private string Constant(CyberLowValue value) => value.Type switch {
			CyberLowType.Bool => value.Bits == 0 ? "0" : "1",
			CyberLowType.I8 => unchecked((sbyte)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.I16 => unchecked((short)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.I32 => unchecked((int)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.I64 or CyberLowType.Isize => unchecked((long)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.U8 => unchecked((byte)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.U16 => unchecked((ushort)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.U32 => unchecked((uint)value.Bits).ToString(CultureInfo.InvariantCulture),
			CyberLowType.U64 or CyberLowType.Usize => value.Bits.ToString(CultureInfo.InvariantCulture),
			CyberLowType.F32 => FormatFloat(BitConverter.UInt32BitsToSingle((uint)value.Bits)),
			CyberLowType.F64 => FormatDouble(BitConverter.Int64BitsToDouble(unchecked((long)value.Bits))),
			CyberLowType.Ptr => value.Bits == 0 ? "null" : $"inttoptr ({PointerIntType()} {value.Bits} to ptr)",
			_ => throw new InvalidOperationException($"Cannot emit constant of type {value.Type}.")
		};

		private static string FormatFloat(float value) {
			// LLVM's textual IR parser does not accept every round-trip decimal as an
			// `float` constant. In particular values such as 0.12156863f are rejected
			// because the decimal spelling is parsed at host double precision and is not
			// an exact textual representation of the target f32 value. LLVM explicitly
			// accepts a 64-bit hexadecimal floating literal for `float` operands; the
			// literal must contain the exact f32 value widened to IEEE-754 binary64.
			// This also preserves signed zero, subnormals, infinities and NaN payloads
			// without locale- or formatter-dependent decimal conversion.
			var widenedBits = unchecked((ulong)BitConverter.DoubleToInt64Bits((double)value));
			return $"0x{widenedBits:X16}";
		}

		private static string FormatDouble(double value) {
			if (double.IsNaN(value)) return "0x7FF8000000000000";
			if (double.IsPositiveInfinity(value)) return "0x7FF0000000000000";
			if (double.IsNegativeInfinity(value)) return "0xFFF0000000000000";
			var text = value.ToString("R", CultureInfo.InvariantCulture);
			return text.Contains('.') || text.Contains('E') || text.Contains('e') ? text : text + ".0";
		}

		private string PointerIntType() => _pointerBits == 32 ? "i32" : "i64";
		private static string Slot(int valueId) => $"%v{valueId}.slot";

		private string FunctionSymbol(int index) {
			if (UsesDirectNativeMain && index == _module.EntryFunction) return ExternalSymbol(_project.Target.EntrySymbol);
			var function = _module.Functions[index];
			if (function.IsExported) return ExternalSymbol(function.Name);
			if (!_splitMode) return $"@__cyber_f{index}";

			// Function indices are an implementation detail of the current whole-project Low IR.
			// Using them as cross-unit linker names would invalidate every object after merely
			// inserting an unrelated function earlier in the graph. Derive a stable internal
			// symbol from source identity + semantic signature instead, so body-only edits touch
			// only the owning source unit.
			var identity = string.Join("|",
				function.DebugInfo?.SourcePath ?? "generated",
				function.Name,
				((byte)function.ReturnType).ToString(CultureInfo.InvariantCulture),
				string.Join(",", function.ParameterTypes.Select(type => ((byte)type).ToString(CultureInfo.InvariantCulture))));
			var hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
			return $"@__cyber_fn_{hash}";
		}

		private static string ExternalSymbol(string name) => $"@\"{EscapeString(name)}\"";

		private static string Temp(string hint) {
			var builder = new StringBuilder("%");
			foreach (var ch in hint)
				builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' ? ch : '_');
			return builder.ToString();
		}

		private IEnumerable<(int Index, CyberLowFunction Function)> AllFunctionPairs() =>
			_module.Functions.Select((function, index) => (index, function));

		private IEnumerable<(int Index, CyberLowFunction Function)> SelectedFunctionPairs() =>
			AllFunctionPairs().Where(pair => IsSelected(pair.Index));

		private bool IsSelected(int index) => _selectedFunctions is null || _selectedFunctions.Contains(index);

		private bool HasOp(CyberLowOp op) => SelectedFunctionPairs().Any(pair => pair.Function.Code.Any(i => i.Op == op));
		private void Line(string value = "") {
			if (_activeDebugLocation is int location
				&& value.StartsWith("  ", StringComparison.Ordinal)
				&& !string.IsNullOrWhiteSpace(value)
				&& !value.TrimStart().StartsWith(';')
				&& !value.Contains("!dbg !", StringComparison.Ordinal)) {
				_text.Append(value).Append(", !dbg !").Append(location).AppendLine();
				return;
			}
			_text.AppendLine(value);
		}
		private static string EscapeString(string value) => value.Replace("\\", "\\5C").Replace("\"", "\\22").Replace("\r", "\\0D").Replace("\n", "\\0A");
		private static string EscapeComment(string value) => value.Replace("\r", " ").Replace("\n", " ");
	}
}
