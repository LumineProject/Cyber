using System.ComponentModel;

namespace Lumine;

/// <summary>
/// Stable bridge used by optional/native JIT assemblies. Native providers bind once to the
/// interface returned by <see cref="Bind"/> and never need InternalsVisibleTo or reflection over
/// interpreter implementation details.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class LumineRuntimeJitBridge {
	public static ILumineJitRuntime Bind(LumineVm vm) {
		ArgumentNullException.ThrowIfNull(vm);
		return new RuntimeAdapter(vm);
	}

	// Compatibility wrappers retained for existing third-party providers compiled against the
	// previous bridge surface. New providers should bind ILumineJitRuntime once per VM/session.
	public static void Validate(LumineVm vm, LumineAssembly module) => Bind(vm).Validate(module);

	public static LValue InvokeInterpreted(
		LumineVm vm,
		LumineAssembly module,
		int functionIndex,
		LValue[] args,
		int depth = 0) => Bind(vm).InvokeInterpreted(module, functionIndex, args, depth);

	public static void ExecuteSlowInstruction(
		LumineVm vm,
		LumineAssembly module,
		int functionIndex,
		int pc,
		LValue[] registers,
		List<ulong> frameAllocations,
		int depth,
		Func<LumineAssembly, int, LValue[], int, LValue> dispatcher) =>
		Bind(vm).ExecuteSlowInstruction(module, functionIndex, pc, registers, frameAllocations, depth, dispatcher);

	public static bool TryFreeFrameAllocation(LumineMemory memory, ulong pointer) {
		ArgumentNullException.ThrowIfNull(memory);
		return memory.TryFreeFrameAllocation(pointer);
	}

	private sealed class RuntimeAdapter : ILumineJitRuntime {
		private readonly LumineVm _vm;

		public RuntimeAdapter(LumineVm vm) => _vm = vm;

		public LumineAssembly RootModule => _vm.Module;
		public LumineMemory Memory => _vm.Memory;
		public LumineSecurityPolicy SecurityPolicy => _vm.SecurityPolicy;
		public int MaxCallDepth => _vm.MaxCallDepth;

		public void Validate(LumineAssembly module) {
			ArgumentNullException.ThrowIfNull(module);
			_vm.ValidateForJit(module);
		}

		public IDisposable EnterExecution(int depth) => _vm.EnterExecution(depth);

		public void Checkpoint(int pc, ulong instructionCost = 1) => _vm.ExecutionCheckpoint(pc, instructionCost);

		public void ConsumeHostCall() => _vm.ConsumeHostCall();
		public void ConsumeAllocation() => _vm.ConsumeAllocation();

		public LValue InvokeInterpreted(LumineAssembly module, int functionIndex, LValue[] args, int depth) {
			ArgumentNullException.ThrowIfNull(module);
			ArgumentNullException.ThrowIfNull(args);
			return _vm.InvokeInterpreted(module, functionIndex, args, depth);
		}

		public void ExecuteSlowInstruction(
			LumineAssembly module,
			int functionIndex,
			int pc,
			LValue[] registers,
			List<ulong> frameAllocations,
			int depth,
			Func<LumineAssembly, int, LValue[], int, LValue> dispatcher) {
			ArgumentNullException.ThrowIfNull(module);
			ArgumentNullException.ThrowIfNull(registers);
			ArgumentNullException.ThrowIfNull(frameAllocations);
			ArgumentNullException.ThrowIfNull(dispatcher);

			_vm.ExecuteJitSlowInstruction(
				module,
				functionIndex,
				pc,
				registers,
				frameAllocations,
				depth,
				(targetModule, targetFunctionIndex, callArgs, callDepth) =>
					dispatcher(targetModule, targetFunctionIndex, callArgs, callDepth));
		}

		public bool TryFreeFrameAllocation(ulong pointer) => _vm.Memory.TryFreeFrameAllocation(pointer);
	}
}
