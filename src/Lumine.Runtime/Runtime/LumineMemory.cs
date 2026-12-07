using System.Buffers.Binary;

namespace Lumine;

public enum LumineAllocationKind : byte {
	Manual = 0,
	Frame = 1,
	Managed = 2,
}

public readonly record struct LumineGcStatistics(
	ulong Collections,
	ulong ManagedBytesBefore,
	ulong ManagedBytesAfter,
	ulong ReclaimedBytes,
	int ManagedObjectsBefore,
	int ManagedObjectsAfter);

/// <summary>
/// Checked virtual address space used by the interpreter.
/// Address 0 is always null. This is intentionally not the host process address space.
///
/// Managed allocations use a conservative, non-moving mark/sweep collector. The collector
/// deliberately keeps object addresses stable so Cyber references/engine handles never need
/// relocation. Freed blocks are reused by later allocations, so collection also prevents the
/// arena high-water mark from growing for short-lived gameplay objects.
/// </summary>
public sealed class LumineMemory {
	private byte[] _memory;
	private ulong _top = 1;
	private readonly Dictionary<ulong, Allocation> _allocations = new();
	private ulong _gcCollections;
	private ulong _managedBytes;
	private int _managedObjects;

	private sealed class Allocation {
		public Allocation(ulong start, ulong size, LumineAllocationKind kind) {
			Start = start;
			Size = size;
			Kind = kind;
		}

		public ulong Start { get; }
		public ulong Size { get; }
		public LumineAllocationKind Kind { get; set; }
		public bool Freed { get; set; }
		public bool Marked { get; set; }
	}

	public LumineMemory(int initialSize = 1024 * 1024, ulong maxBytes = int.MaxValue) {
		if (maxBytes < 64) throw new ArgumentOutOfRangeException(nameof(maxBytes),
			"Lumine VM memory limit must be at least 64 bytes.");
		MaxBytes = Math.Min(maxBytes, int.MaxValue);
		if (initialSize < 64) initialSize = 64;
		if ((ulong)initialSize > MaxBytes) initialSize = checked((int)MaxBytes);
		_memory = new byte[initialSize];
	}

	/// <summary>Maximum virtual arena size. This caps script-addressable VM memory, not host/JIT metadata.</summary>
	public ulong MaxBytes { get; }

	/// <summary>High-water virtual address used by allocations. Freed blocks may be reused by future allocations.</summary>
	public ulong HighWaterBytes => _top > 0 ? _top - 1 : 0;

	public ulong ManagedBytes => _managedBytes;
	public int ManagedObjectCount => _managedObjects;
	public ulong GcCollections => _gcCollections;

	public ulong Alloc(ulong size) => AllocInternal(size, LumineAllocationKind.Manual);

	public ulong AllocManaged(ulong size) => AllocInternal(size, LumineAllocationKind.Managed);

	internal ulong AllocFrame(ulong size) => AllocInternal(size, LumineAllocationKind.Frame);

	private ulong AllocInternal(ulong size, LumineAllocationKind kind) {
		if (size == 0) size = 1;
		size = AlignUp(size, 8);

		// First-fit reuse keeps the implementation deterministic and avoids an additional
		// allocator data structure. A reused block keeps its original size; the unused tail
		// remains part of the allocation and can be scanned safely by the conservative GC.
		foreach (var allocation in _allocations.Values.OrderBy(a => a.Start)) {
			if (!allocation.Freed || allocation.Size < size) continue;
			allocation.Freed = false;
			allocation.Marked = false;
			allocation.Kind = kind;
			if (kind == LumineAllocationKind.Managed) {
				_managedBytes = checked(_managedBytes + allocation.Size);
				_managedObjects++;
			}
			_memory.AsSpan(checked((int)allocation.Start), checked((int)allocation.Size)).Clear();
			return allocation.Start;
		}

		var start = AlignUp(_top, 8);
		var end = checked(start + size);
		if (end > MaxBytes) throw new LumineTrap($"Lumine VM memory quota exceeded: requested end={end} bytes, limit={MaxBytes} bytes.");
		EnsureCapacity(end);
		_top = end;
		_allocations.Add(start, new Allocation(start, size, kind));
		if (kind == LumineAllocationKind.Managed) {
			_managedBytes = checked(_managedBytes + size);
			_managedObjects++;
		}
		return start;
	}

	public void Free(ulong ptr) {
		if (ptr == 0) throw new LumineTrap("free(null) is not allowed in Lumine VM.");
		if (!_allocations.TryGetValue(ptr, out var allocation))
			throw new LumineTrap($"Invalid free at 0x{ptr:X}.");
		if (allocation.Freed)
			throw new LumineTrap($"Double free at 0x{ptr:X}.");
		if (allocation.Kind == LumineAllocationKind.Managed)
			throw new LumineTrap($"Managed object at 0x{ptr:X} cannot be freed explicitly; release references and let the Lumine GC reclaim it.");
		allocation.Freed = true;
	}

	internal bool TryFreeFrameAllocation(ulong ptr) {
		if (ptr == 0 || !_allocations.TryGetValue(ptr, out var allocation) || allocation.Freed ||
			allocation.Kind != LumineAllocationKind.Frame)
			return false;
		allocation.Freed = true;
		return true;
	}

	/// <summary>
	/// Runs a conservative non-moving mark/sweep collection over managed allocations.
	/// Every supplied pointer is treated as a root. Managed objects are scanned in pointer-size
	/// words; words that point anywhere inside another managed allocation keep that allocation alive.
	/// False positives can retain an object for an extra collection but can never free a reachable object.
	/// </summary>
	public LumineGcStatistics CollectManaged(IEnumerable<ulong> roots) {
		ArgumentNullException.ThrowIfNull(roots);
		var beforeBytes = ManagedBytes;
		var beforeObjects = ManagedObjectCount;

		foreach (var allocation in _allocations.Values)
			allocation.Marked = false;

		var liveManaged = _allocations.Values
			.Where(allocation => !allocation.Freed && allocation.Kind == LumineAllocationKind.Managed)
			.OrderBy(allocation => allocation.Start)
			.ToArray();
		var queue = new Queue<Allocation>();
		Allocation? FindManaged(ulong pointer) {
			var lo = 0;
			var hi = liveManaged.Length - 1;
			while (lo <= hi) {
				var mid = lo + ((hi - lo) >> 1);
				var allocation = liveManaged[mid];
				if (pointer < allocation.Start) {
					hi = mid - 1;
					continue;
				}
				var end = checked(allocation.Start + allocation.Size);
				if (pointer >= end) {
					lo = mid + 1;
					continue;
				}
				return allocation;
			}
			return null;
		}
		void MarkPointer(ulong pointer) {
			if (pointer == 0) return;
			var target = FindManaged(pointer);
			if (target is null || target.Marked) return;
			target.Marked = true;
			queue.Enqueue(target);
		}

		foreach (var root in roots)
			MarkPointer(root);

		// Conservative roots can also live inside VM-owned stack/manual blocks (for example
		// a ref struct, a native-style aggregate, or legacy code that stores a managed object
		// reference in checked VM memory). Scan every live non-managed allocation once before
		// traversing the managed object graph. This makes the collector safe across the whole
		// VM address space while still allowing managed blocks themselves to be reclaimed.
		foreach (var allocation in _allocations.Values) {
			if (allocation.Freed || allocation.Kind == LumineAllocationKind.Managed) continue;
			for (ulong offset = 0; offset + 8 <= allocation.Size; offset += 8) {
				var candidate = BinaryPrimitives.ReadUInt64LittleEndian(
					_memory.AsSpan(checked((int)(allocation.Start + offset)), 8));
				MarkPointer(candidate);
			}
		}

		while (queue.Count != 0) {
			var allocation = queue.Dequeue();
			// Managed Cyber object layouts are 8-byte aligned. Scanning every aligned word is
			// intentionally conservative and keeps the GC independent of source-level type metadata.
			for (ulong offset = 0; offset + 8 <= allocation.Size; offset += 8) {
				var candidate = BinaryPrimitives.ReadUInt64LittleEndian(
					_memory.AsSpan(checked((int)(allocation.Start + offset)), 8));
				MarkPointer(candidate);
			}
		}

		ulong reclaimed = 0;
		foreach (var allocation in _allocations.Values) {
			if (allocation.Freed || allocation.Kind != LumineAllocationKind.Managed || allocation.Marked) continue;
			allocation.Freed = true;
			reclaimed = checked(reclaimed + allocation.Size);
			_managedBytes -= allocation.Size;
			_managedObjects--;
		}

		_gcCollections++;
		return new LumineGcStatistics(
			_gcCollections,
			beforeBytes,
			ManagedBytes,
			reclaimed,
			beforeObjects,
			ManagedObjectCount);
	}

	public LValue Load(ulong ptr, LType type) {
		var size = SizeOf(type);
		var span = SliceChecked(ptr, size);

		return type switch {
			LType.Bool => LValue.Bool(span[0] != 0),
			LType.I8 => LValue.I8(unchecked((sbyte)span[0])),
			LType.U8 => LValue.U8(span[0]),
			LType.I16 => LValue.I16(BinaryPrimitives.ReadInt16LittleEndian(span)),
			LType.U16 => LValue.U16(BinaryPrimitives.ReadUInt16LittleEndian(span)),
			LType.I32 => LValue.I32(BinaryPrimitives.ReadInt32LittleEndian(span)),
			LType.U32 => LValue.U32(BinaryPrimitives.ReadUInt32LittleEndian(span)),
			LType.I64 or LType.Isize => new LValue(type,
				unchecked((ulong)BinaryPrimitives.ReadInt64LittleEndian(span))),
			LType.U64 or LType.Usize => new LValue(type, BinaryPrimitives.ReadUInt64LittleEndian(span)),
			LType.F32 => LValue.F32(BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(span))),
			LType.F64 => LValue.F64(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(span))),
			LType.Ptr => LValue.Ptr(BinaryPrimitives.ReadUInt64LittleEndian(span)),
			_ => throw new LumineTrap($"Cannot load value of type {type}.")
		};
	}

	public void Store(ulong ptr, LValue value) {
		var size = SizeOf(value.Type);
		var span = SliceChecked(ptr, size);

		switch (value.Type) {
			case LType.Bool:
			case LType.I8:
			case LType.U8:
				span[0] = (byte)value.Bits;
				break;
			case LType.I16:
			case LType.U16:
				BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)value.Bits);
				break;
			case LType.I32:
			case LType.U32:
			case LType.F32:
				BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)value.Bits);
				break;
			case LType.I64:
			case LType.U64:
			case LType.F64:
			case LType.Isize:
			case LType.Usize:
			case LType.Ptr:
				BinaryPrimitives.WriteUInt64LittleEndian(span, value.Bits);
				break;
			default:
				throw new LumineTrap($"Cannot store value of type {value.Type}.");
		}
	}

	public void Copy(ulong dst, ulong src, ulong size) {
		var source = SliceChecked(src, checked((int)size)).ToArray();
		source.CopyTo(SliceChecked(dst, checked((int)size)));
	}

	/// <summary>Fill a checked VM allocation range; never write to unmanaged host memory.</summary>
	public void Fill(ulong dst, byte value, ulong size) {
		// Validate the destination even when the byte count is zero, so a
		// freed/invalid address cannot silently succeed for a zero-length fill.
		SliceChecked(dst, checked((int)size)).Fill(value);
	}

	/// <summary>Copies bytes from VM memory into a host span without exposing the backing arena.</summary>
	public void Read(ulong ptr, Span<byte> destination) {
		if (destination.Length == 0) return;
		SliceChecked(ptr, destination.Length).CopyTo(destination);
	}

	/// <summary>Copies bytes from a host span into checked VM memory.</summary>
	public void Write(ulong ptr, ReadOnlySpan<byte> source) {
		if (source.Length == 0) return;
		source.CopyTo(SliceChecked(ptr, source.Length));
	}

	public byte[] ReadBytes(ulong ptr, int length) {
		if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
		return length == 0 ? [] : SliceChecked(ptr, length).ToArray();
	}

	private Span<byte> SliceChecked(ulong ptr, int size) {
		if (ptr == 0) throw new LumineTrap("Null pointer dereference.");
		if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));

		var allocation = FindAllocation(ptr, (ulong)size);
		if (allocation.Freed)
			throw new LumineTrap($"Use-after-free at 0x{ptr:X}.");

		return _memory.AsSpan(checked((int)ptr), size);
	}

	private Allocation FindAllocation(ulong ptr, ulong size) {
		foreach (var allocation in _allocations.Values) {
			var end = checked(ptr + size);
			var allocEnd = checked(allocation.Start + allocation.Size);
			if (ptr >= allocation.Start && end <= allocEnd)
				return allocation;
		}

		throw new LumineTrap($"Out-of-bounds memory access at 0x{ptr:X}, size={size}.");
	}

	public static int SizeOf(LType type) => type switch {
		LType.Bool or LType.I8 or LType.U8 => 1,
		LType.I16 or LType.U16 => 2,
		LType.I32 or LType.U32 or LType.F32 => 4,
		LType.I64 or LType.U64 or LType.F64 or LType.Isize or LType.Usize or LType.Ptr => 8,
		_ => throw new LumineTrap($"Type {type} has no runtime memory size.")
	};

	private void EnsureCapacity(ulong required) {
		if (required <= (ulong)_memory.Length) return;
		var next = (ulong)_memory.Length;
		while (next < required) next = checked(next * 2);
		if (next > MaxBytes) next = MaxBytes;
		if (next < required || next > int.MaxValue) throw new LumineTrap("Lumine interpreter memory limit exceeded.");
		Array.Resize(ref _memory, (int)next);
	}

	private static ulong AlignUp(ulong value, ulong alignment) =>
		(value + alignment - 1) & ~(alignment - 1);
}
