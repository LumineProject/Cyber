using System.Diagnostics;

namespace Lumine;

/// <summary>
/// Per-top-level-call resource limits. A zero limit means unlimited. Limits are reset for every
/// public Run/Invoke operation and are shared by all nested interpreted/JIT calls in that operation.
/// </summary>
public readonly record struct LumineExecutionLimits(
	ulong MaxInstructions = 0,
	ulong MaxHostCalls = 0,
	ulong MaxAllocations = 0,
	TimeSpan MaxWallTime = default) {
	public static LumineExecutionLimits Unlimited => default;

	public LumineExecutionLimits Validate() {
		if (MaxWallTime < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(MaxWallTime), "MaxWallTime cannot be negative.");
		return this;
	}
}

public enum LumineExecutionAbortReason {
	None = 0,
	Interrupted = 1,
	InstructionLimit = 2,
	HostCallLimit = 3,
	AllocationLimit = 4,
	WallTimeLimit = 5,
}

/// <summary>Snapshot from the most recently completed/aborted top-level execution.</summary>
public readonly record struct LumineExecutionStatistics(
	ulong Instructions,
	ulong HostCalls,
	ulong Allocations,
	TimeSpan Elapsed,
	LumineExecutionAbortReason AbortReason);

/// <summary>
/// Host-side execution abort. This is intentionally distinct from a script <see cref="LumineTrap"/>:
/// a sandbox/engine budget terminated execution rather than bytecode explicitly trapping.
/// </summary>
public sealed class LumineExecutionAbortException : Exception {
	public LumineExecutionAbortException(LumineExecutionAbortReason reason, string message)
		: base(message) => Reason = reason;

	public LumineExecutionAbortReason Reason { get; }
}

/// <summary>
/// Stable runtime surface consumed by out-of-assembly JIT providers. Providers should use this
/// contract instead of depending on LumineVm internal implementation methods.
/// </summary>
public interface ILumineJitRuntime {
	LumineAssembly RootModule { get; }
	LumineMemory Memory { get; }
	LumineSecurityPolicy SecurityPolicy { get; }
	int MaxCallDepth { get; }

	void Validate(LumineAssembly module);
	IDisposable EnterExecution(int depth);
	void Checkpoint(int pc, ulong instructionCost = 1);
	void ConsumeHostCall();
	void ConsumeAllocation();
	LValue InvokeInterpreted(LumineAssembly module, int functionIndex, LValue[] args, int depth);
	void ExecuteSlowInstruction(
		LumineAssembly module,
		int functionIndex,
		int pc,
		LValue[] registers,
		List<ulong> frameAllocations,
		int depth,
		Func<LumineAssembly, int, LValue[], int, LValue> dispatcher);
	bool TryFreeFrameAllocation(ulong pointer);
}

internal sealed class LumineExecutionController {
	private readonly object _gate = new();
	private ExecutionState? _active;
	private LumineExecutionLimits _limits;
	private LumineExecutionStatistics _last;
	private int _interruptRequested;

	public LumineExecutionController(LumineExecutionLimits limits) => _limits = limits.Validate();

	public LumineExecutionLimits Limits {
		get { lock (_gate) return _limits; }
		set { lock (_gate) _limits = value.Validate(); }
	}

	public LumineExecutionStatistics LastStatistics {
		get { lock (_gate) return _last; }
	}

	public bool InterruptRequested => Volatile.Read(ref _interruptRequested) != 0;

	public void RequestInterrupt() => Volatile.Write(ref _interruptRequested, 1);
	public void ClearInterrupt() => Volatile.Write(ref _interruptRequested, 0);

	public IDisposable Enter(int depth) {
		if (depth != 0) return NoopScope.Instance;
		lock (_gate) {
			if (_active is not null)
				throw new InvalidOperationException("Concurrent execution of the same LumineVm is not supported. Fork a VM for concurrent work.");
			var state = new ExecutionState(_limits, Stopwatch.GetTimestamp());
			Volatile.Write(ref _active, state);
			return new RootScope(this, state);
		}
	}

	public void Checkpoint(int pc, ulong instructionCost) {
		var state = Volatile.Read(ref _active);
		if (state is null) return;

		if (InterruptRequested)
			Abort(state, LumineExecutionAbortReason.Interrupted, $"Lumine execution interrupted at bytecode pc {pc}.");

		if (instructionCost != 0) {
			state.Instructions = checked(state.Instructions + instructionCost);
			if (state.Limits.MaxInstructions != 0 && state.Instructions > state.Limits.MaxInstructions)
				Abort(state, LumineExecutionAbortReason.InstructionLimit,
					$"Lumine instruction budget exceeded at bytecode pc {pc}: {state.Instructions} > {state.Limits.MaxInstructions}.");
		}

		CheckWallTime(state, pc);
	}

	public void ConsumeHostCall() {
		var state = Volatile.Read(ref _active);
		if (state is null) return;
		state.HostCalls = checked(state.HostCalls + 1);
		if (state.Limits.MaxHostCalls != 0 && state.HostCalls > state.Limits.MaxHostCalls)
			Abort(state, LumineExecutionAbortReason.HostCallLimit,
				$"Lumine host-call budget exceeded: {state.HostCalls} > {state.Limits.MaxHostCalls}.");
		CheckWallTime(state, -1);
	}

	public void ConsumeAllocation() {
		var state = Volatile.Read(ref _active);
		if (state is null) return;
		state.Allocations = checked(state.Allocations + 1);
		if (state.Limits.MaxAllocations != 0 && state.Allocations > state.Limits.MaxAllocations)
			Abort(state, LumineExecutionAbortReason.AllocationLimit,
				$"Lumine allocation budget exceeded: {state.Allocations} > {state.Limits.MaxAllocations}.");
		CheckWallTime(state, -1);
	}

	private void CheckWallTime(ExecutionState state, int pc) {
		if (state.Limits.MaxWallTime == TimeSpan.Zero) return;
		var elapsed = Stopwatch.GetElapsedTime(state.StartTimestamp);
		if (elapsed > state.Limits.MaxWallTime)
			Abort(state, LumineExecutionAbortReason.WallTimeLimit,
				pc >= 0
					? $"Lumine wall-time budget exceeded at bytecode pc {pc}: {elapsed.TotalMilliseconds:F3} ms > {state.Limits.MaxWallTime.TotalMilliseconds:F3} ms."
					: $"Lumine wall-time budget exceeded: {elapsed.TotalMilliseconds:F3} ms > {state.Limits.MaxWallTime.TotalMilliseconds:F3} ms.");
	}

	private static void Abort(ExecutionState state, LumineExecutionAbortReason reason, string message) {
		state.AbortReason = reason;
		throw new LumineExecutionAbortException(reason, message);
	}

	private void Leave(ExecutionState state) {
		lock (_gate) {
			if (!ReferenceEquals(_active, state)) return;
			_last = new LumineExecutionStatistics(
				state.Instructions,
				state.HostCalls,
				state.Allocations,
				Stopwatch.GetElapsedTime(state.StartTimestamp),
				state.AbortReason);
			Volatile.Write(ref _active, null);
		}
	}

	private sealed class ExecutionState {
		public ExecutionState(LumineExecutionLimits limits, long startTimestamp) {
			Limits = limits;
			StartTimestamp = startTimestamp;
		}

		public LumineExecutionLimits Limits { get; }
		public long StartTimestamp { get; }
		public ulong Instructions { get; set; }
		public ulong HostCalls { get; set; }
		public ulong Allocations { get; set; }
		public LumineExecutionAbortReason AbortReason { get; set; }
	}

	private sealed class RootScope : IDisposable {
		private LumineExecutionController? _owner;
		private readonly ExecutionState _state;

		public RootScope(LumineExecutionController owner, ExecutionState state) {
			_owner = owner;
			_state = state;
		}

		public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(_state);
	}

	private sealed class NoopScope : IDisposable {
		public static readonly NoopScope Instance = new();
		public void Dispose() { }
	}
}
