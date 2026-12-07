namespace Cyber.Compiler.Lowering;

/// <summary>
/// Backend-neutral control-flow view over the compact linear Low IR.
/// The linear encoding remains convenient for Lumine bytecode serialization,
/// while native backends consume actual basic blocks rather than inventing one
/// LLVM block per instruction.
/// </summary>
public sealed class CyberLowControlFlowGraph {
	private CyberLowControlFlowGraph(
		CyberLowFunction function,
		CyberLowBasicBlock[] blocks,
		int[] blockByInstruction,
		bool[] reachable) {
		Function = function;
		Blocks = blocks;
		BlockByInstruction = blockByInstruction;
		Reachable = reachable;
	}

	public CyberLowFunction Function { get; }
	public CyberLowBasicBlock[] Blocks { get; }
	public int[] BlockByInstruction { get; }
	public bool[] Reachable { get; }

	public static CyberLowControlFlowGraph Build(CyberLowFunction function) {
		ArgumentNullException.ThrowIfNull(function);
		if (function.Code.Length == 0)
			return new CyberLowControlFlowGraph(function, [], [], []);

		var leaders = new SortedSet<int> { 0 };
		for (var pc = 0; pc < function.Code.Length; pc++) {
			var instruction = function.Code[pc];
			switch (instruction.Op) {
				case CyberLowOp.Jump:
					leaders.Add(instruction.A);
					AddFollowingLeader(pc, function.Code.Length, leaders);
					break;
				case CyberLowOp.Branch:
					leaders.Add(instruction.B);
					leaders.Add(instruction.C);
					AddFollowingLeader(pc, function.Code.Length, leaders);
					break;
				case CyberLowOp.Return:
				case CyberLowOp.Trap:
					AddFollowingLeader(pc, function.Code.Length, leaders);
					break;
			}
		}

		var starts = leaders.ToArray();
		var blockByInstruction = new int[function.Code.Length];
		var blocks = new CyberLowBasicBlock[starts.Length];
		for (var i = 0; i < starts.Length; i++) {
			var start = starts[i];
			var end = i + 1 < starts.Length ? starts[i + 1] : function.Code.Length;
			for (var pc = start; pc < end; pc++)
				blockByInstruction[pc] = i;
			blocks[i] = new CyberLowBasicBlock(i, start, end, [], []);
		}

		var predecessors = Enumerable.Range(0, blocks.Length).Select(_ => new HashSet<int>()).ToArray();
		var successors = Enumerable.Range(0, blocks.Length).Select(_ => new HashSet<int>()).ToArray();

		for (var i = 0; i < blocks.Length; i++) {
			var block = blocks[i];
			if (block.Start >= block.EndExclusive)
				continue;

			var last = function.Code[block.EndExclusive - 1];
			switch (last.Op) {
				case CyberLowOp.Jump:
					AddEdge(i, blockByInstruction[last.A], predecessors, successors);
					break;
				case CyberLowOp.Branch:
					AddEdge(i, blockByInstruction[last.B], predecessors, successors);
					AddEdge(i, blockByInstruction[last.C], predecessors, successors);
					break;
				case CyberLowOp.Return:
				case CyberLowOp.Trap:
					break;
				default:
					if (i + 1 < blocks.Length)
						AddEdge(i, i + 1, predecessors, successors);
					break;
			}
		}

		for (var i = 0; i < blocks.Length; i++)
			blocks[i] = blocks[i] with {
				Predecessors = predecessors[i].Order().ToArray(),
				Successors = successors[i].Order().ToArray()
			};

		var reachable = new bool[blocks.Length];
		if (blocks.Length != 0) {
			var stack = new Stack<int>();
			stack.Push(0);
			while (stack.Count != 0) {
				var block = stack.Pop();
				if (reachable[block]) continue;
				reachable[block] = true;
				foreach (var successor in blocks[block].Successors)
					stack.Push(successor);
			}
		}

		return new CyberLowControlFlowGraph(function, blocks, blockByInstruction, reachable);
	}

	private static void AddFollowingLeader(int pc, int count, SortedSet<int> leaders) {
		if (pc + 1 < count)
			leaders.Add(pc + 1);
	}

	private static void AddEdge(
		int from,
		int to,
		HashSet<int>[] predecessors,
		HashSet<int>[] successors) {
		successors[from].Add(to);
		predecessors[to].Add(from);
	}
}

public sealed record CyberLowBasicBlock(
	int Id,
	int Start,
	int EndExclusive,
	int[] Predecessors,
	int[] Successors) {
	public int Length => EndExclusive - Start;
}
