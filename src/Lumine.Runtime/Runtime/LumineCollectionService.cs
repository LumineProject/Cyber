using System.Collections.Concurrent;

namespace Lumine;

public enum LumineCollectionKind : int {
	List = 0,
	Queue = 1,
	Stack = 2,
	HashSet = 3,
}

/// <summary>
/// Per-VM handle store for Cyber generic collections. Values remain LValue scalars/handles,
/// so collection storage never exposes CLR object references to script code.
/// </summary>
public sealed class LumineCollectionService : IDisposable {
	private sealed class Entry {
		public required ulong Handle { get; init; }
		public required LumineCollectionKind Kind { get; init; }
		public required LType ElementType { get; init; }
		public object Gate { get; } = new();
		public List<LValue> List { get; } = [];
		public Queue<LValue> Queue { get; } = new();
		public Stack<LValue> Stack { get; } = new();
		public HashSet<LValue> Set { get; } = [];
	}

	private readonly ConcurrentDictionary<ulong, Entry> _entries = new();
	private long _nextHandle;
	private int _disposed;

	public ulong Create(LumineCollectionKind kind, LType elementType) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		if (elementType == LType.Void) throw new ArgumentException("Collection element type cannot be void.",
			nameof(elementType));
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		var entry = new Entry { Handle = handle, Kind = kind, ElementType = elementType };
		if (!_entries.TryAdd(handle, entry)) throw new InvalidOperationException("Collection handle collision.");
		return handle;
	}

	public int Count(ulong handle) {
		var entry = Get(handle);
		lock (entry.Gate) {
			return entry.Kind switch {
				LumineCollectionKind.List => entry.List.Count,
				LumineCollectionKind.Queue => entry.Queue.Count,
				LumineCollectionKind.Stack => entry.Stack.Count,
				LumineCollectionKind.HashSet => entry.Set.Count,
				_ => throw new LumineTrap($"Unsupported collection kind {entry.Kind}.")
			};
		}
	}

	public void Clear(ulong handle) {
		var entry = Get(handle);
		lock (entry.Gate) {
			switch (entry.Kind) {
				case LumineCollectionKind.List: entry.List.Clear();
				break;
				case LumineCollectionKind.Queue: entry.Queue.Clear();
				break;
				case LumineCollectionKind.Stack: entry.Stack.Clear();
				break;
				case LumineCollectionKind.HashSet: entry.Set.Clear();
				break;
				default: throw new LumineTrap($"Unsupported collection kind {entry.Kind}.");
			}
		}
	}

	public void ListAdd(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) entry.List.Add(value);
	}

	public LValue ListGet(ulong handle, int index) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		lock (entry.Gate) {
			if ((uint)index >= (uint)entry.List.Count) throw new LumineTrap($"List index {index} is outside 0..{entry.List.Count - 1}.");
			return entry.List[index];
		}
	}

	public void ListSet(ulong handle, int index, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) {
			if ((uint)index >= (uint)entry.List.Count) throw new LumineTrap($"List index {index} is outside 0..{entry.List.Count - 1}.");
			entry.List[index] = value;
		}
	}

	public void ListRemoveAt(ulong handle, int index) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		lock (entry.Gate) {
			if ((uint)index >= (uint)entry.List.Count) throw new LumineTrap($"List index {index} is outside 0..{entry.List.Count - 1}.");
			entry.List.RemoveAt(index);
		}
	}

	public void ListInsert(ulong handle, int index, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) {
			if ((uint)index > (uint)entry.List.Count) throw new LumineTrap($"List insertion index {index} is outside 0..{entry.List.Count}.");
			entry.List.Insert(index, value);
		}
	}

	public bool ListRemove(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.List.Remove(value);
	}

	public int ListIndexOf(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.List.IndexOf(value);
	}

	public bool ListContains(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.List);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.List.Contains(value);
	}

	public void QueueEnqueue(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.Queue);
		ValidateValue(entry, value);
		lock (entry.Gate) entry.Queue.Enqueue(value);
	}

	public LValue QueueDequeue(ulong handle) {
		var entry = RequireKind(handle, LumineCollectionKind.Queue);
		lock (entry.Gate) {
			if (entry.Queue.Count == 0) throw new LumineTrap("Queue is empty.");
			return entry.Queue.Dequeue();
		}
	}

	public LValue QueuePeek(ulong handle) {
		var entry = RequireKind(handle, LumineCollectionKind.Queue);
		lock (entry.Gate) {
			if (entry.Queue.Count == 0) throw new LumineTrap("Queue is empty.");
			return entry.Queue.Peek();
		}
	}

	public bool QueueContains(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.Queue);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.Queue.Contains(value);
	}

	public void StackPush(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.Stack);
		ValidateValue(entry, value);
		lock (entry.Gate) entry.Stack.Push(value);
	}

	public LValue StackPop(ulong handle) {
		var entry = RequireKind(handle, LumineCollectionKind.Stack);
		lock (entry.Gate) {
			if (entry.Stack.Count == 0) throw new LumineTrap("Stack is empty.");
			return entry.Stack.Pop();
		}
	}

	public LValue StackPeek(ulong handle) {
		var entry = RequireKind(handle, LumineCollectionKind.Stack);
		lock (entry.Gate) {
			if (entry.Stack.Count == 0) throw new LumineTrap("Stack is empty.");
			return entry.Stack.Peek();
		}
	}

	public bool StackContains(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.Stack);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.Stack.Contains(value);
	}

	public bool SetAdd(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.HashSet);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.Set.Add(value);
	}

	public bool SetRemove(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.HashSet);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.Set.Remove(value);
	}

	public bool SetContains(ulong handle, LValue value) {
		var entry = RequireKind(handle, LumineCollectionKind.HashSet);
		ValidateValue(entry, value);
		lock (entry.Gate) return entry.Set.Contains(value);
	}

	public LValue[] Snapshot(ulong handle) {
		var entry = Get(handle);
		lock (entry.Gate) {
			return entry.Kind switch {
				LumineCollectionKind.List => [.. entry.List],
				LumineCollectionKind.Queue => [.. entry.Queue],
				LumineCollectionKind.Stack => [.. entry.Stack.Reverse()],
				LumineCollectionKind.HashSet => [.. entry.Set],
				_ => []
			};
		}
	}

	public LType ElementType(ulong handle) => Get(handle).ElementType;

	/// <summary>Returns VM pointers retained inside collection values for the Lumine object GC.</summary>
	internal ulong[] SnapshotPointerRoots() {
		var roots = new List<ulong>();
		foreach (var entry in _entries.Values) {
			if (entry.ElementType != LType.Ptr) continue;
			lock (entry.Gate) {
				IEnumerable<LValue> values = entry.Kind switch {
					LumineCollectionKind.List => entry.List,
					LumineCollectionKind.Queue => entry.Queue,
					LumineCollectionKind.Stack => entry.Stack,
					LumineCollectionKind.HashSet => entry.Set,
					_ => Array.Empty<LValue>()
				};
				foreach (var value in values)
					if (value.Bits != 0) roots.Add(value.Bits);
			}
		}
		return roots.ToArray();
	}

	public bool Release(ulong handle) => _entries.TryRemove(handle, out _);

	private Entry RequireKind(ulong handle, LumineCollectionKind kind) {
		var entry = Get(handle);
		if (entry.Kind != kind) throw new LumineTrap($"Collection handle {handle} is {entry.Kind}, expected {kind}.");
		return entry;
	}

	private Entry Get(ulong handle) {
		if (handle == 0 || !_entries.TryGetValue(handle, out var entry))
			throw new LumineTrap($"Invalid collection handle {handle}.");
		return entry;
	}

	private static void ValidateValue(Entry entry, LValue value) {
		if (value.Type != entry.ElementType)
			throw new LumineTrap($"Collection {entry.Handle} stores {entry.ElementType}, got {value.Type}.");
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		_entries.Clear();
	}
}
